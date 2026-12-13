using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>
    /// "Real delay" latency test (v2rayN-style): routes a real HTTP request through each server
    /// and times the round trip. Spins up a dedicated throwaway xray core with its own ports and
    /// config — completely separate from the live connection owned by <see cref="XrayService"/> —
    /// so it works even when nothing is connected and never disturbs the user's active session.
    ///
    /// A chain is measured through both hops (its exit hop dialing through its entry hop, as the
    /// live config builds it), so its number is the full chain's round trip.
    /// </summary>
    public sealed class RealLatencyProbeService
    {
        private readonly SettingsService _settings;
        private readonly TunService _tunService;

        /// <summary>
        /// Live "a TUN session currently owns the default route" check, wired by the composition
        /// root (same callback pattern as ControlPanelViewModel.GetSelectedServer). Preferred over
        /// settings.IsTunMode, which is persisted runtime state that lags the UI toggle and can
        /// survive a crash as a stale true.
        /// </summary>
        public Func<bool> IsTunActive { get; set; } = () => false;

        public RealLatencyProbeService(SettingsService settings, TunService tunService)
        {
            _settings = settings;
            _tunService = tunService;
        }

        // HTTPS on purpose. Some CDN/Worker-fronted nodes never relay plaintext HTTP to a domain
        // target (and SOCKS5 here hands the core the hostname, not an IP), so the http:// form of
        // this URL timed out on every node of such a subscription even though they browse fine.
        // Same URL as mihomo's default health check.
        private const string TestUrl = "https://www.gstatic.com/generate_204";

        // Overall budget for one server's whole warm-up-then-measure cycle. 7s (vs v2rayN's 10s):
        // a usable node returns its 204 well under this, and the shorter ceiling caps how long
        // silent black-hole nodes stall the batch tail.
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(7);

        // Probe each server twice on a *reused* (keep-alive) connection and keep the fastest:
        // the first request pays the one-time tunnel + TLS handshake (very pricey for reality),
        // the second rides the warm connection and reflects steady-state RTT (≈ a TCP ping).
        // This is exactly what v2rayN's GetRealPingTime does, so the numbers line up with it.
        private const int ProbeIterations = 2;
        private const int InterProbeDelayMs = 100;

        // Up to 32 in-flight probes through the single test core. Comfortably safe — still more
        // conservative than v2rayN (which runs a whole page concurrently with no per-item cap),
        // and xray (Go) / .NET handle it trivially; the warm-up-take-min above keeps measurements
        // stable even under brief contention. Halves the wave count vs 16 for dozens of nodes.
        private const int MaxConcurrency = 32;

        // Upper bound on waiting for the throwaway core's readiness line (printed after every
        // socks inbound is bound — see XrayReadySignal). Normally arrives in tens of ms; the
        // cap reproduces the old fixed-delay behavior if the core stays silent.
        private static readonly TimeSpan CoreReadyCap = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How many nodes the core may reject, one restart each, before the run is given up as
        /// failed. A rejection is a config-parse error, so each restart costs a process spawn
        /// plus a parse of the whole config (about 180 ms at 2,000 nodes); the cap bounds a list
        /// made almost entirely of unloadable nodes. Plaintext nodes the core is certain to
        /// refuse never reach the core, so they do not count against it.
        /// </summary>
        private const int MaxRejectedNodes = 32;

        // Dedicated config path, separate from XrayService's xray_config.json so a test never
        // clobbers the live session's config file.
        private static readonly string ConfigPath = AppPaths.XraySpeedtestConfigPath;

        // One run at a time: every run writes ConfigPath and deletes it when done, so a
        // single-node test overlapping the toolbar sweep would hand one core the other's config
        // (its probes then hit ports nobody listens on).
        private readonly SemaphoreSlim _runGate = new(1, 1);

        /// <summary>Populated when the test core fails to start; empty on success.</summary>
        public string LastError { get; private set; } = string.Empty;

        /// <summary>
        /// Probes every server in <paramref name="servers"/> and reports each result through
        /// <paramref name="onResult"/> (latency in ms, or -1 for timeout/failure) as it lands.
        /// The HTTP timing runs off the UI thread for accuracy; <paramref name="onResult"/> is
        /// marshalled back to the calling (UI) thread, so it may touch bound state directly.
        /// </summary>
        /// <param name="availableServers">The whole server list, which chains resolve their hops
        /// from (a hop may be outside <paramref name="servers"/>). Read on the calling (UI)
        /// thread, so the live collection is fine.</param>
        public async Task ProbeAllAsync(
            IReadOnlyList<ServerEntry> servers,
            IEnumerable<ServerEntry> availableServers,
            Action<ServerEntry, int> onResult,
            CancellationToken ct = default)
        {
            // No ConfigureAwait(false): the run must start on the caller's (UI) thread, whose
            // context it captures for onResult and on which it reads availableServers.
            await _runGate.WaitAsync(ct);
            try
            {
                await ProbeAllCoreAsync(servers, availableServers, onResult, ct);
            }
            finally
            {
                _runGate.Release();
            }
        }

        private async Task ProbeAllCoreAsync(
            IReadOnlyList<ServerEntry> servers,
            IEnumerable<ServerEntry> availableServers,
            Action<ServerEntry, int> onResult,
            CancellationToken ct)
        {
            LastError = string.Empty;
            if (servers.Count == 0)
                return;

            if (!File.Exists(XrayService.ExePath))
            {
                LastError = Loc.Format("Xray_ExeNotFound", XrayService.ExePath);
                foreach (var s in servers)
                    onResult(s, -1);
                return;
            }

            // Resolve against the live collection on the UI thread. Edits and subscription
            // refreshes can mutate the same entries while the worker is building its config.
            var entries = new List<SpeedtestNode>(servers.Count);
            foreach (var s in servers)
            {
                ct.ThrowIfCancellationRequested();
                if (XrayConfigBuilder.TryResolveHops(s, availableServers, out var exit, out var chainEntry)
                    && !XrayConfigBuilder.IsRefusedAsPlaintext(exit)
                    && (chainEntry is null || !XrayConfigBuilder.IsRefusedAsPlaintext(chainEntry)))
                    entries.Add(SpeedtestNode.Capture(s, exit, chainEntry));
                else
                    onResult(s, -1);
            }
            if (entries.Count < servers.Count)
                Debug.WriteLine($"[RealLatencyProbe] 跳过 {servers.Count - entries.Count} 个内核必拒的明文节点或链路不全的链式节点");
            if (entries.Count == 0)
                return;

            var ui = SynchronizationContext.Current;
            void Report(ServerEntry server, int ms)
            {
                if (ui is null)
                    onResult(server, ms);
                else
                    ui.Post(_ => onResult(server, ms), null);
            }

            // A cached settings read completes synchronously. Explicitly hand off the whole
            // run so even the first port allocation and config build are off the dispatcher.
            var settings = await _settings.LoadSettingsAsync();
            var tunActive = IsTunActive();
            var configuredInterface = settings.TunOutboundInterface;
            await Task.Run(() => RunCoreAsync(entries, tunActive, configuredInterface, Report, ct), ct);
        }

        private async Task RunCoreAsync(
            List<SpeedtestNode> entries,
            bool tunActive,
            string? configuredInterface,
            Action<ServerEntry, int> report,
            CancellationToken ct)
        {
            Process? process = null;

            try
            {
                // The live core's TUN routing does not protect the separate test core.
                var outboundInterface = tunActive
                    ? _tunService.ResolveOutboundInterface(configuredInterface)
                    : null;
                Debug.WriteLine($"[RealLatencyProbe] 测速出口网卡: {outboundInterface ?? "系统默认路由"}");

                for (int i = 0; i < entries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    entries[i] = entries[i] with { Port = LoopbackPort.PickFree() };
                }

                // Write the dedicated multi-inbound speed-test config and start the
                // throwaway core on it. One config carries every node, and the core refuses the
                // whole file over a single outbound it will not load (a removed Shadowsocks
                // cipher, a plaintext node step 1 could not rule on). Its error names that
                // outbound, so that node is reported failed and the core restarted without it;
                // otherwise one such node in a subscription fails the test for every other.
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                int rejectedNodes = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    string configJson = XrayConfigBuilder.BuildSpeedtestConfig(entries, outboundInterface);
                    await File.WriteAllTextAsync(ConfigPath, configJson, ct).ConfigureAwait(false);

                    var output = new StringBuilder();
                    process = await StartCoreAsync(output, ct).ConfigureAwait(false);
                    if (!process.HasExited)
                        break;

                    // Exited is not yet drained: wait for the redirected streams to reach EOF so
                    // the "Failed to start" line is in the log before it is read for the tag.
                    await XrayService.DrainOutputAsync(process, ct).ConfigureAwait(false);
                    string log;
                    lock (output) log = output.ToString().Trim();
                    string failure = XrayService.DescribeStartFailure(log, process.ExitCode, out var diagnosis);
                    process.Dispose();
                    process = null;

                    int rejected = XrayConfigBuilder.SpeedtestEntryIndex(diagnosis.OutboundTag);
                    if (rejected < 0 || rejected >= entries.Count || ++rejectedNodes > MaxRejectedNodes)
                    {
                        // Not a failure one node can be blamed for (or far too many of them).
                        LastError = failure;
                        foreach (var e in entries)
                            report(e.Server, -1);
                        return;
                    }

                    Debug.WriteLine($"[RealLatencyProbe] 内核拒绝节点 #{rejected}: {failure}");
                    report(entries[rejected].Server, -1);
                    entries.RemoveAt(rejected);
                    if (entries.Count == 0)
                    {
                        LastError = failure;
                        return;
                    }
                }

                // Probe each server through its own socks port (capped concurrency).
                using var throttle = new SemaphoreSlim(MaxConcurrency);
                var tasks = new List<Task>(entries.Count);
                foreach (var e in entries)
                    tasks.Add(ProbeOneAsync(e.Server, e.Port, throttle, report, ct));

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // entries, not servers: a node the core rejected above already has its result.
                LastError = ex.Message;
                foreach (var e in entries)
                    report(e.Server, -1);
            }
            finally
            {
                // Tear down the throwaway core and its temp config.
                KillAndDispose(process);

                try
                {
                    if (File.Exists(ConfigPath))
                        File.Delete(ConfigPath);
                }
                catch { }
            }
        }

        /// <summary>
        /// Launches the throwaway core on <see cref="ConfigPath"/> and waits until it reports
        /// its inbounds up, exits, or <see cref="CoreReadyCap"/> passes. The caller owns the
        /// returned process and tells the outcomes apart by <see cref="Process.HasExited"/>.
        /// </summary>
        /// <param name="output">Receives everything the core prints; lock it to read.</param>
        private static async Task<Process> StartCoreAsync(StringBuilder output, CancellationToken ct)
        {
            var process = new Process { StartInfo = XrayService.CreateCoreStartInfo(ConfigPath) };
            try
            {
                var readySignal = XrayReadySignal.Attach(process);
                // xray logs to both stdout and stderr; capture both so a failed start has a reason.
                void Capture(string? line)
                {
                    if (line is null) return;
                    lock (output) output.AppendLine(line);
                }
                process.OutputDataReceived += (_, e) => Capture(e.Data);
                process.ErrorDataReceived += (_, e) => Capture(e.Data);

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await readySignal.WaitAsync(CoreReadyCap, ct).ConfigureAwait(false);
                return process;
            }
            catch
            {
                // Never handed to the caller, so its finally cannot clean this one up.
                KillAndDispose(process);
                throw;
            }
        }

        private static void KillAndDispose(Process? process)
        {
            if (process is null)
                return;

            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }

            process.Dispose();
        }

        private static async Task ProbeOneAsync(
            ServerEntry server,
            int port,
            SemaphoreSlim throttle,
            Action<ServerEntry, int> report,
            CancellationToken ct)
        {
            await throttle.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"socks5://127.0.0.1:{port}"),
                    UseProxy = true
                };
                using var client = new HttpClient(handler);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(ProbeTimeout);

                // Warm up, then measure: reuse the same client so later requests ride the
                // kept-alive connection (no repeated tunnel/TLS handshake). Keep the fastest —
                // that's the steady-state RTT, mirroring v2rayN's real-ping.
                var best = -1;
                for (var i = 0; i < ProbeIterations; i++)
                {
                    var stopwatch = Stopwatch.StartNew();
                    using (await client.GetAsync(TestUrl, timeoutCts.Token).ConfigureAwait(false))
                    {
                        stopwatch.Stop();
                    }

                    var ms = (int)Math.Round(stopwatch.Elapsed.TotalMilliseconds);
                    if (ms >= 0 && (best < 0 || ms < best))
                        best = ms;

                    if (i < ProbeIterations - 1)
                        await Task.Delay(InterProbeDelayMs, timeoutCts.Token).ConfigureAwait(false);
                }

                report(server, best);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Timeout, connection refused, proxy/handshake failure → unreachable.
                report(server, -1);
            }
            finally
            {
                throttle.Release();
            }
        }
    }
}
