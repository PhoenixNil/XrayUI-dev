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
        public static readonly string ExePath = Path.Combine(
            AppContext.BaseDirectory, "Assets", "engine", "xray.exe");

        public static readonly string RulesDir = Path.Combine(
            AppContext.BaseDirectory, "Assets", "rules");

        private static readonly string ConfigPath = AppPaths.XrayConfigPath;

        private const int LogBufferMax = 500;

        // Cap on waiting for the readiness line (see XrayReadySignal); normally tens of ms.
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
        /// The core process ended without being asked to. Never raised by the stop and shutdown paths,
        /// unlike RunningChanged(false). It does fire for a core that dies while starting, so a
        /// subscriber has to check whether a session was up. Raised on a thread-pool thread.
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
        /// The message for a core that exited during startup: its log, after a localized hint when
        /// <see cref="CoreStartupDiagnosis"/> knows the cause, or the bare exit code when it printed
        /// nothing.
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

                // Exited surfaces bad configs, port clashes and TUN elevation failures at once.
                // TimedOut with the process still alive counts as success.
                var readyStopwatch = Stopwatch.StartNew();
                var outcome = await readySignal.WaitAsync(StartupReadyCap);
                readyStopwatch.Stop();

                // For diagnosing an occasionally slow start.
                var readyLabel = outcome switch
                {
                    XrayReadySignal.Outcome.Ready => "Ready",
                    XrayReadySignal.Outcome.Exited => "Exited",
                    _ => "TimedOut"
                };
                AppendLog($"[XrayUI] core readiness: {readyLabel} in {readyStopwatch.ElapsedMilliseconds} ms");

                if (outcome == XrayReadySignal.Outcome.Exited || _process.HasExited)
                {
                    // Exited can fire before the redirected streams deliver their last lines, and the
                    // "Failed to start" reason is the very last one (1 run in 400 missed it under
                    // load). Bounded, so a handle held open elsewhere cannot hang the start.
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
        /// Stops the core without flushing the OS DNS cache: on the restart path, which every routing or
        /// DNS change takes, the next session refills it anyway.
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
        /// Clears fake IPs (198.18.0.0/15) a FakeDNS run may have left in the Windows resolver cache.
        /// Harmless otherwise, so every stop does it without tracking the last config.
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
