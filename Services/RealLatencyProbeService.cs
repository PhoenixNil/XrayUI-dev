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
    /// The "real delay" latency test: times a real HTTP request through each server, on a throwaway
    /// xray core with its own ports and config. Works with nothing connected and never touches the
    /// live session. A chain is measured through both hops, as the live config dials it.
    /// </summary>
    public sealed class RealLatencyProbeService(SettingsService settings, TunService tunService)
    {
        /// <summary>True while a TUN session owns the default route; set by MainViewModel. Not
        /// settings.IsTunMode, which lags the UI toggle and can survive a crash as a stale
        /// true.</summary>
        public Func<bool> IsTunActive { get; set; } = () => false;

        // HTTPS on purpose: some CDN/Worker-fronted nodes never relay plaintext HTTP to a domain
        // target, so an http:// URL times out on nodes that browse fine. Same URL as mihomo's default
        // health check.
        private const string TestUrl = "https://www.gstatic.com/generate_204";

        // For one server's whole warm-up-and-measure cycle. A usable node answers well under this,
        // and it caps how long silent black-hole nodes hold up the batch.
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(7);

        // On one kept-alive connection, keeping the fastest: the first request pays for the tunnel
        // and TLS handshake, the second shows the steady-state RTT. Same as v2rayN, so the numbers
        // compare.
        private const int ProbeIterations = 2;
        private const int InterProbeDelayMs = 100;

        // Keeping the fastest of the two probes is what keeps the numbers stable at this concurrency.
        private const int MaxConcurrency = 32;

        // Cap on waiting for the core's readiness line (see XrayReadySignal); normally tens of ms.
        private static readonly TimeSpan CoreReadyCap = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How many nodes the core may reject, at one restart each, before the run fails. A restart
        /// costs a process spawn plus a parse of the whole config (about 180 ms at 2,000 nodes).
        /// Plaintext nodes the core is certain to refuse never reach it, so they don't count.
        /// </summary>
        private const int MaxRejectedNodes = 32;

        private static readonly string ConfigPath = AppPaths.XraySpeedtestConfigPath;

        // One run at a time: every run writes ConfigPath and deletes it when done, so a
        // single-node test overlapping the toolbar sweep would hand one core the other's config
        // (its probes then hit ports nobody listens on).
        private readonly SemaphoreSlim _runGate = new(1, 1);

        /// <summary>Populated when the test core fails to start; empty on success.</summary>
        public string LastError { get; private set; } = string.Empty;

        /// <summary>
        /// Reports each server's latency (ms, or -1 for a failure) through
        /// <paramref name="onResult"/> as it lands, on the calling (UI) thread. The timing itself runs
        /// off that thread, for accuracy.
        /// </summary>
        /// <param name="availableServers">The whole server list: a chain's hops may lie outside
        /// <paramref name="servers"/>. Read on the calling thread, so the live collection is
        /// fine.</param>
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
            List<SpeedtestNode> entries = [with(capacity: servers.Count)];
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
            var current = await settings.LoadSettingsAsync();
            var tunActive = IsTunActive();
            var configuredInterface = current.TunOutboundInterface;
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
                    ? tunService.ResolveOutboundInterface(configuredInterface)
                    : null;
                Debug.WriteLine($"[RealLatencyProbe] 测速出口网卡: {outboundInterface ?? "系统默认路由"}");

                for (int i = 0; i < entries.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    entries[i] = entries[i] with { Port = LoopbackPort.PickFree() };
                }

                // One config carries every node, and the core refuses the whole file over a single
                // outbound it will not load (a removed Shadowsocks cipher, a plaintext node that
                // IsRefusedAsPlaintext could not rule on). Its error names that outbound, so that node
                // is reported failed and the core restarted without it.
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

                using var throttle = new SemaphoreSlim(MaxConcurrency);
                List<Task> tasks = [with(capacity: entries.Count)];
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
                    process.Kill();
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
