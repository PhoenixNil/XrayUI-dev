using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Helpers;

namespace XrayUI.Services
{
    public partial class XrayService
    {
        // Public so helper cores (e.g. RealLatencyProbeService's throwaway speed-test core) can
        // launch the same engine without duplicating the path.
        public static readonly string ExePath = Path.Combine(
            AppContext.BaseDirectory, "Assets", "engine", "xray.exe");

        public static readonly string RulesDir = Path.Combine(
            AppContext.BaseDirectory, "Assets", "rules");

        private static readonly string ConfigPath = AppPaths.XrayConfigPath;

        private const int LogBufferMax = 500;

        // Upper bound on waiting for the readiness line of a freshly launched core (see
        // XrayReadySignal). Normally Ready lands in tens of ms; this cap only bites when
        // the core stays silent, where it reproduces the old fixed-delay behavior.
        private static readonly TimeSpan StartupReadyCap = TimeSpan.FromSeconds(3);

        private Process? _process;

        private StringBuilder _startupLog = new();
        private bool _collectStartupLog;
        private readonly Lock _startupLogLock = new();

        // Fixed-size ring buffer: O(1) append + oldest-drop, no array shifting.
        private readonly string[] _logBuffer = new string[LogBufferMax];
        private int _logHead;    // index of the next write slot
        private int _logCount;   // number of valid entries (<= LogBufferMax)
        private readonly Lock _bufferLock = new();

        public bool IsRunning => _process is { HasExited: false };

        public string LastError { get; private set; } = string.Empty;

        /// <summary>
        /// Route-test API of the running core, or null when nothing is running or the config
        /// exposes none. Set before RunningChanged(true) fires and cleared before (false) does.
        /// </summary>
        public RouteTestEndpoint? RouteTest { get; private set; }

        public event EventHandler<string>? LogReceived;

        public event EventHandler<bool>? RunningChanged;

        /// <summary>
        /// The core process ended without being asked to. Never raised by the stop and shutdown
        /// paths, which is what sets it apart from RunningChanged(false): the tray exit stops the
        /// core on a background thread while the UI is still live, and must not read as a crash.
        /// It does fire for a core that dies while starting, so a subscriber has to check whether
        /// a session was up. Raised on a thread-pool thread.
        /// </summary>
        public event EventHandler? CoreExited;

        /// <summary>Exit code of a core that ended by itself, until the next stop or start clears
        /// it. Null while one is running or after a normal stop.</summary>
        public int? ExitCode => _process is { HasExited: true } process ? process.ExitCode : null;

        public IReadOnlyList<string> GetLogBuffer()
        {
            lock (_bufferLock)
            {
                if (_logCount == 0) return [];

                var snapshot = new string[_logCount];
                if (_logCount < LogBufferMax)
                {
                    // Not yet wrapped — data is contiguous in [0, _logCount)
                    Array.Copy(_logBuffer, 0, snapshot, 0, _logCount);
                }
                else
                {
                    // Wrapped — oldest at _logHead, newest at _logHead-1
                    int tailCount = LogBufferMax - _logHead;
                    Array.Copy(_logBuffer, _logHead, snapshot, 0, tailCount);
                    Array.Copy(_logBuffer, 0, snapshot, tailCount, _logHead);
                }
                return snapshot;
            }
        }

        public void ClearLogBuffer()
        {
            lock (_bufferLock)
            {
                Array.Clear(_logBuffer, 0, _logBuffer.Length);
                _logHead = 0;
                _logCount = 0;
            }
        }

        internal void AppendDiagnosticLog(string line) => AppendLog(line);

        private void AppendLog(string line)
        {
            lock (_bufferLock)
            {
                _logBuffer[_logHead] = line;
                _logHead = (_logHead + 1) % LogBufferMax;
                if (_logCount < LogBufferMax)
                {
                    _logCount++;
                }
            }

            LogReceived?.Invoke(this, line);
        }

        private void BeginStartupLogCapture()
        {
            lock (_startupLogLock)
            {
                _startupLog = new StringBuilder();
                _collectStartupLog = true;
            }
        }

        private void AppendStartupLog(string line)
        {
            lock (_startupLogLock)
            {
                if (!_collectStartupLog)
                {
                    return;
                }

                _startupLog.AppendLine(line);
            }
        }

        private string StopStartupLogCaptureAndRead()
        {
            lock (_startupLogLock)
            {
                _collectStartupLog = false;
                var text = _startupLog.Length > 0
                    ? _startupLog.ToString().Trim()
                    : string.Empty;
                _startupLog = new StringBuilder();
                return text;
            }
        }

        private void StopStartupLogCapture()
        {
            lock (_startupLogLock)
            {
                _collectStartupLog = false;
                _startupLog = new StringBuilder();
            }
        }

        /// <summary>
        /// How a core is launched on a config file. Shared with the latency probe's throwaway
        /// core so the two cannot drift apart on arguments, asset location or the orphan guard.
        /// </summary>
        internal static ProcessStartInfo CreateCoreStartInfo(string configPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ExePath,
                Arguments = $"run -config \"{configPath}\"",
                WorkingDirectory = Path.GetDirectoryName(ExePath)!,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Kernel-level safety net, bound at process creation: if the UI process dies
                // any way (taskkill /F, AV crash, OOM) the kernel kills xray.exe too.
                KillOnParentExit = true
            };
            psi.EnvironmentVariables["XRAY_LOCATION_ASSET"] = RulesDir;
            return psi;
        }

        /// <summary>
        /// The message for a core that exited during startup: its log, with a localized
        /// explanation in front when the error names a cause <see cref="CoreStartupDiagnosis"/>
        /// knows (the hint says what to change, the log still says where the core found it),
        /// or the bare exit code when it printed nothing.
        /// </summary>
        /// <param name="diagnosis">What was recognized, for callers that act on it.</param>
        internal static string DescribeStartFailure(
            string startupLog, int exitCode, out CoreStartupDiagnosis diagnosis)
        {
            diagnosis = CoreStartupDiagnosis.Parse(startupLog);
            if (startupLog.Length == 0)
                return Loc.Format("Xray_ExitedImmediately", exitCode);

            string? hint = diagnosis.Problem switch
            {
                CoreStartupProblem.PlaintextProxy => L.Xray_Hint_PlaintextProxy,
                CoreStartupProblem.UnknownCipher => Loc.Format("Xray_Hint_UnknownCipher", diagnosis.Detail),
                CoreStartupProblem.MissingGeoCategory => Loc.Format("Xray_Hint_MissingGeoCategory", diagnosis.Detail),
                _ => null
            };

            return hint is null
                ? startupLog
                : hint + Environment.NewLine + Environment.NewLine + startupLog;
        }

        /// <param name="config">The config to run. Its route-test endpoint is published once the
        /// core is up.</param>
        public async Task<bool> StartAsync(BuiltXrayConfig config)
        {
            if (IsRunning)
            {
                // Restart path (e.g. ReapplyRoutingAsync): skip the DNS flush — the new xray
                // session is about to repopulate the resolver cache anyway, and flushing
                // adds avoidable latency to every routing/DNS/proxy-mode toggle.
                await StopCoreAsync();
            }

            LastError = string.Empty;

            if (!File.Exists(ExePath))
            {
                LastError = Loc.Format("Xray_ExeNotFound", ExePath);
                AppendLog(Loc.Format("XrayLog_Error", LastError));
                return false;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                await File.WriteAllTextAsync(ConfigPath, config.Json);

                _process = new Process
                {
                    StartInfo = CreateCoreStartInfo(ConfigPath),
                    EnableRaisingEvents = true
                };
                var readySignal = XrayReadySignal.Attach(_process);

                _process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is null) return;
                    AppendStartupLog(e.Data);
                    AppendLog(e.Data);
                };

                _process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is null) return;
                    AppendStartupLog(e.Data);
                    AppendLog(e.Data);
                };

                _process.Exited += OnProcessExited;

                BeginStartupLogCapture();
                _process.Start();
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();

                AppendLog(Loc.Format("XrayLog_Started", ExePath));
                AppendLog(Loc.Format("XrayLog_Config", ConfigPath));

                // Ready typically lands well under 100ms; Exited surfaces bad configs / port
                // clashes / TUN elevation failures immediately instead of after a fixed wait.
                // TimedOut with the process still alive counts as success, same as before.
                var readyStopwatch = Stopwatch.StartNew();
                var outcome = await readySignal.WaitAsync(StartupReadyCap);
                readyStopwatch.Stop();

                // Diagnostic for "occasionally slow start": logs how long the readiness wait
                // actually took and how it resolved.
                var readyLabel = outcome switch
                {
                    XrayReadySignal.Outcome.Ready => "Ready",
                    XrayReadySignal.Outcome.Exited => "Exited",
                    _ => "TimedOut"
                };
                AppendLog($"[XrayUI] core readiness: {readyLabel} in {readyStopwatch.ElapsedMilliseconds} ms");

                if (outcome == XrayReadySignal.Outcome.Exited || _process.HasExited)
                {
                    // Exited can fire before the redirected streams have delivered their last
                    // lines, and the core's "Failed to start" reason is the last line it prints.
                    // Measured on 26.11.9 with every core busy: 1 run in 400 read the log without
                    // it at Exited, none after WaitForExitAsync, which also waits for both
                    // streams to reach EOF. Bounded, so a handle held open elsewhere cannot hang
                    // the start; on timeout the log is read as it stands.
                    await DrainOutputAsync(_process);
                    var startupLog = StopStartupLogCaptureAndRead();
                    LastError = DescribeStartFailure(startupLog, _process.ExitCode, out _);
                    AppendLog(Loc.Format("XrayLog_StartFailed", LastError));
                    return false;
                }

                StopStartupLogCapture();
                RouteTest = config.RouteTest;
                RunningChanged?.Invoke(this, true);
                return true;
            }
            catch (Exception ex)
            {
                StopStartupLogCapture();
                LastError = ex.Message;
                AppendLog(Loc.Format("XrayLog_Exception", ex.Message));
                return false;
            }
        }

        public async Task StopAsync()
        {
            await StopCoreAsync();
            FlushSystemDnsCache();
        }

        /// <summary>
        /// Kills the xray process and tears down state, without flushing the OS DNS cache.
        /// Used by StartAsync on the restart path so reapply doesn't pay DNS flush latency
        /// on every routing/DNS/proxy-mode toggle. No-op if not running.
        /// </summary>
        private async Task StopCoreAsync()
        {
            if (_process is null)
            {
                return;
            }

            _process.Exited -= OnProcessExited;
            RouteTest = null;

            try
            {
                if (!_process.HasExited)
                {
                    // Not the process tree: the core starts no processes of its own, and looking
                    // for some opens every process on the machine, about 20 ms on the UI thread.
                    _process.Kill();
                }

                await _process.WaitForExitAsync();
            }
            catch
            {
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }

            AppendLog(L.XrayLog_Stopped);
            RunningChanged?.Invoke(this, false);
        }

        /// <summary>
        /// Best-effort DNS resolver cache flush to clear any cached fake IPs (198.18.0.0/15) that
        /// might linger in the Windows resolver cache after a FakeDNS-enabled run. Harmless
        /// when FakeDNS was not used. Runs unconditionally on every stop to keep XrayService
        /// stateless w.r.t. last-run config.
        /// </summary>
        private void FlushSystemDnsCache()
        {
            try
            {
                if (!DnsFlushResolverCache())
                {
                    Debug.WriteLine($"[DNS] DnsFlushResolverCache failed: {Marshal.GetLastWin32Error()}");
                }
            }
            catch (Exception ex)
            {
                // best-effort, never block stop on this
                Debug.WriteLine($"[DNS] DnsFlushResolverCache exception: {ex.Message}");
            }
        }

        [DllImport("dnsapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DnsFlushResolverCache();

        public void StopForShutdown()
        {
            var process = _process;
            if (process is null)
            {
                return;
            }

            process.Exited -= OnProcessExited;
            _process = null;
            RouteTest = null;

            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(500);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }

            AppendLog(L.XrayLog_Shutdown);
            RunningChanged?.Invoke(this, false);
        }

        private static readonly TimeSpan OutputDrainCap = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Waits until an exited process's redirected stdout/stderr have been read to EOF, so
        /// every line has reached the DataReceived handlers. Best effort, capped at
        /// <see cref="OutputDrainCap"/>. Shared with the latency probe's throwaway core.
        /// </summary>
        internal static async Task DrainOutputAsync(Process process, CancellationToken ct = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(OutputDrainCap);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        private void OnProcessExited(object? sender, EventArgs e)
        {
            RouteTest = null;
            AppendLog(L.XrayLog_ProcessExited);
            RunningChanged?.Invoke(this, false);
            CoreExited?.Invoke(this, EventArgs.Empty);
        }
    }
}
