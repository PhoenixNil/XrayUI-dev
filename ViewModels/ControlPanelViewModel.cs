using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    public partial class ControlPanelViewModel(
        IDialogService dialogs,
        SettingsService settings,
        XrayService xray,
        TunService tunService,
        IUpdateService update,
        ConfigProfileStore profiles) : ObservableObject
    {
        private readonly IDialogService _dialogs = dialogs;
        private readonly SettingsService _settings = settings;
        private readonly XrayService _xray = xray;
        private readonly TunService _tunService = tunService;
        private readonly ConfigProfileStore _profiles = profiles;
        private readonly IUpdateService _update = update;
        private UpdateInfo? _availableUpdate;
        private IReadOnlyList<string> _availableUpdateNotes = [];
        // Guards OnIsTunModeChanged from firing the dialog when we update internally
        private bool _isTunInternalUpdate;

        // Tracks the server host of the currently active TUN session (for cleanup)
        private string? _currentTunServerHost;

        // The local proxy port the running config exposes, captured at start and on every reapply:
        // the proxy-mode toggle re-points the system proxy without building a config to read it from.
        private int? _activeLocalProxyPort;

        // Mirrors AppSettings.Use*ConfigProfile so the gear menu can gate on it synchronously.
        private bool _useTunConfigProfile;
        private bool _useProxyConfigProfile;

        public XrayService XrayService => _xray;
        public SettingsService SettingsService => _settings;

        public Func<ServerEntry?> GetSelectedServer { get; set; } = static () => null;

        public Func<IEnumerable<ServerEntry>> GetAllServers { get; set; } = static () => [];

        public Func<bool> CanStartSelectedServer { get; set; } = static () => false;

        // Snapshot of the server xray is actually running with, so reapply restarts
        // against the live session rather than whatever is now selected in the list.
        private ServerEntry? _activeServer;
        private string _activeServerName = string.Empty;

        public ServerEntry? ActiveServer => IsRunning ? _activeServer : null;

        /// <summary>Id of the node xray is running right now, or null when stopped.</summary>
        public string? ActiveServerId => ActiveServer?.Id;

        /// <summary>The local socks/http port the running config exposes, or null when xray is stopped
        /// or the active config profile has no such inbound on a fixed port. Everything that dials the
        /// core in-process reads this, not <see cref="LocalPort"/>, which is the configured value: a
        /// profile may have moved the port.</summary>
        public int? ActiveLocalProxyPort => IsRunning ? _activeLocalProxyPort : null;

        // HTTP supports both HTTP-only profiles and Xray's socks/mixed inbounds.
        public string? ActiveLocalProxyUrl =>
            ActiveLocalProxyPort is { } port ? $"http://127.0.0.1:{port}" : null;

        // Serializes start, stop, switch, reapply and the unwind of a core that died.
        private readonly SemaphoreSlim _reapplyLock = new(1, 1);

        /// <summary>True while a start, stop, switch, reapply or crash unwind is under way.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsModeToggleEnabled))]
        [NotifyPropertyChangedFor(nameof(IsBuiltInConfigEnabled))]
        [NotifyPropertyChangedFor(nameof(IsTunToggleEnabled))]
        [NotifyPropertyChangedFor(nameof(IsNotReapplying))]
        [NotifyPropertyChangedFor(nameof(StatusText))]
        public partial bool IsReapplying { get; private set; }

        partial void OnIsReapplyingChanged(bool value) => NotifyStartStopStateChanged();

        /// <summary>For x:Bind, which can't negate.</summary>
        public bool IsNotReapplying => !IsReapplying;

        public bool CanStartStop => !IsReapplying && (IsRunning || CanStartSelectedServer());

        public void NotifyStartStopStateChanged()
        {
            OnPropertyChanged(nameof(CanStartStop));
            StartStopCommand.NotifyCanExecuteChanged();
        }

        public event EventHandler? ShowLogsRequested;
        public event EventHandler? ShowPersonalizeRequested;
        public event EventHandler<CustomRulesViewModel>? ShowCustomRulesRequested;
        /// <summary>Carries the slot to open on alongside the VM: the window has to seed it
        /// before InitializeComponent, so it cannot read the mode off the VM afterwards.</summary>
        public readonly record struct ConfigProfileRequest(ConfigProfileViewModel ViewModel, bool TunSlot);

        public event EventHandler<ConfigProfileRequest>? ShowConfigProfilesRequested;

        // ── Running state ─────────────────────────────────────────────────────────────────────────────────────────────

        [ObservableProperty]
        public partial string StartStopButtonContent { get; private set; } = L.ControlPanel_Start;

        [ObservableProperty]
        public partial bool StartStopButtonChecked { get; private set; }

        [ObservableProperty]
        public partial bool IsRunning { get; set; }

        public string StatusText =>
            IsReapplying ? L.ControlPanel_StatusApplying :
            IsRunning    ? _activeServerName :
                           L.ControlPanel_StatusNotRunning;

        partial void OnIsRunningChanged(bool value)
        {
            StartStopButtonContent = value ? L.ControlPanel_Stop : L.ControlPanel_Start;
            StartStopButtonChecked = value;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsModeToggleEnabled));
            OnPropertyChanged(nameof(IsBuiltInConfigEnabled));
            OnPropertyChanged(nameof(IsTunToggleEnabled));
            NotifyStartStopStateChanged();
        }

        // ── Start / Stop ──────────────────────────────────────────────────────

        [RelayCommand(CanExecute = nameof(CanStartStop))]
        private async Task StartStop()
        {
            if (!CanStartStop) return;

            try
            {
                // Held for the whole stop or start, with IsReapplying set, so a switch (double-click,
                // subscription auto-switch, jump list) can't interleave and stomp the session state.
                var stopping = IsRunning;
                await _reapplyLock.WaitAsync();
                try
                {
                    if (IsRunning != stopping) return;

                    IsReapplying = true;
                    try
                    {
                        if (stopping) await StopCurrentSessionAsync();
                        else await StartSelectedServerAsync();
                    }
                    // A failed start is unwound while the gate is still held.
                    catch (Exception ex) when (!stopping)
                    {
                        await HandleStartStopFailureAsync(ex);
                    }
                    finally
                    {
                        IsReapplying = false;
                    }
                }
                finally
                {
                    _reapplyLock.Release();
                }
            }
            catch (Exception ex)
            {
                await HandleStartStopFailureAsync(ex);
            }
        }

        public async Task SwitchToSelectedServerAsync()
        {
            if (!IsRunning) return;
            if (IsReapplying) return;

            var selectedServer = GetSelectedServer();
            if (selectedServer is null || ReferenceEquals(selectedServer, _activeServer))
                return;

            await _reapplyLock.WaitAsync();
            try
            {
                if (!IsRunning) return;

                selectedServer = GetSelectedServer();
                if (selectedServer is null || ReferenceEquals(selectedServer, _activeServer))
                    return;

                IsReapplying = true;
                try
                {
                    await StopCurrentSessionAsync();
                    await StartSelectedServerAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ControlPanel] Switch server failed: {ex}");
                    await HandleStartStopFailureAsync(ex);
                }
                finally
                {
                    IsReapplying = false;
                }
            }
            finally
            {
                _reapplyLock.Release();
            }
        }

        /// <summary>Connect to an explicit taskbar target, preserving an existing session's mode.
        /// Selection and the start/switch share the same gate as other connection operations.</summary>
        public async Task ConnectFromJumpListAsync(string serverId, Func<bool> selectServer, bool useDefaultMode)
        {
            await _reapplyLock.WaitAsync();
            try
            {
                IsReapplying = true;
                if (!await SelectTargetAsync()) return;

                // A session whose xray already died is stopped like a live one, but the
                // connect then counts as a cold start.
                var live = IsRunning && _xray.IsRunning;
                if (live && string.Equals(ActiveServerId, serverId, StringComparison.Ordinal)) return;
                if (IsRunning) await StopCurrentSessionAsync();

                if (!live && useDefaultMode)
                {
                    // For this session only: SetProxyMode is the sole writer of the saved proxy
                    // mode, so the next normal launch comes back in the mode the user chose.
                    SetTunEnabledSilently(false);
                    IsSystemProxyEnabled = true;
                }

                // Selection may change while stopping; the explicit request remains authoritative.
                if (!await SelectTargetAsync()) return;
                await StartSelectedServerAsync();
            }
            catch (Exception ex) { await HandleStartStopFailureAsync(ex); }
            finally
            {
                IsReapplying = false;
                _reapplyLock.Release();
            }

            async Task<bool> SelectTargetAsync()
            {
                if (selectServer() && CanStartSelectedServer()) return true;
                await _dialogs.ShowErrorAsync(L.JumpList_Title, L.JumpList_Unavailable);
                return false;
            }
        }

        private async Task StopCurrentSessionAsync()
        {
            await CleanupTunStateAsync();
            await _xray.StopAsync();
            if (IsSystemProxyEnabled && !IsTunMode)
                SystemProxyService.ClearProxy();
            ClearActiveSession();
        }

        /// <summary>
        /// The core ended by itself. Unwinds the session the way a user stop does, so the system proxy
        /// isn't left pointing at a dead port, then says so. Call on the UI thread. Checked again under
        /// the gate, because a start, stop or reapply may already have dealt with it.
        /// </summary>
        public async Task HandleCoreExitedAsync()
        {
            int? exitCode;

            await _reapplyLock.WaitAsync();
            try
            {
                if (!IsRunning || _xray.IsRunning) return;

                exitCode = _xray.ExitCode;
                IsReapplying = true;
                try
                {
                    await StopCurrentSessionAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ControlPanel] Cleanup after core exit failed: {ex}");
                    SystemProxyService.ClearProxy();
                    ClearActiveSession();
                }
                finally
                {
                    IsReapplying = false;
                }
            }
            finally
            {
                _reapplyLock.Release();
            }

            // Outside the gate, so the user can reconnect from the tray or a hotkey while the
            // message is still up.
            try
            {
                await _dialogs.ShowErrorAsync(L.Error_ConnectionLost,
                    Loc.Format("Error_CoreExited", exitCode?.ToString() ?? "?"));
            }
            catch (Exception ex)
            {
                // Another dialog is open; the state shown by the window is already correct.
                Debug.WriteLine($"[ControlPanel] Could not report the core exit: {ex.Message}");
            }
        }

        private void ClearActiveSession()
        {
            _activeServer = null;
            _activeServerName = string.Empty;
            _activeLocalProxyPort = null;
            IsRunning = false;
        }

        /// <param name="serverOverride">Starts this server instead of the list selection. TUN
        /// reapply passes the live node, since the selection may have moved off it.</param>
        private async Task<bool> StartSelectedServerAsync(ServerEntry? serverOverride = null)
        {
            var server = serverOverride ?? GetSelectedServer();
            if (server is null)
            {
                await _dialogs.ShowErrorAsync(L.Error_NoServer, L.Error_NoServerMsg);
                return false;
            }

            // One consistent mode for the whole start sequence: the preflight/cleanup
            // awaits below keep the UI interactive, so the live IsTunMode property can
            // be toggled mid-start and must not drive the post-start bookkeeping.
            var tunMode = IsTunMode;

            var appSettings = await _settings.LoadSettingsAsync();
            ApplyLiveSessionState(appSettings, tunMode);
            if (appSettings.WantsAutoConnectTarget)
                appSettings.LastAutoConnectServerId = server.Id;

            if (tunMode)
            {
                if (!await RunTunPreflightAsync()) return false;
                await CleanupPersistedTunRoutesAsync(appSettings);
            }

            var built = await BuildForNextStartAsync(server, appSettings, tunMode);
            var ok = await _xray.StartAsync(built);

            if (!ok)
            {
                var detail = string.IsNullOrEmpty(_xray.LastError)
                    ? L.Error_XrayStartFailed
                    : _xray.LastError;
                await _dialogs.ShowErrorAsync(L.Error_StartFailed, detail);
                return false;
            }

            if (tunMode)
            {
                // xray, elevated like this process, sets up the TUN adapter and routes itself
                // (autoSystemRoutingTable). Only the host the core dials directly (for a chain, its
                // entry hop) is remembered here, for cleanup.
                _currentTunServerHost = built.DialedHost;
                appSettings.LastTunServerHost = built.DialedHost;
                await TrySaveSettingsAsync(appSettings, "persist TUN runtime state");
            }
            else
            {
                appSettings.LastTunServerHost    = null;
                ApplySystemProxy(built.SystemProxyPort);
                await TrySaveSettingsAsync(appSettings, "persist system proxy settings");
            }

            _activeServer            = server;
            _activeServerName        = server.Name;
            _activeLocalProxyPort   = built.SystemProxyPort;
            IsRunning = true;


            return true;
        }

        /// <summary>
        /// The config the selected node would use on its next start, without starting anything. Works
        /// on a clone, so the live UI values don't leak into SettingsService's cached instance.
        /// </summary>
        public async Task<string?> BuildSelectedConfigPreviewAsync(string? routingRegion = null)
        {
            var server = GetSelectedServer();
            if (server is null || !CanStartSelectedServer()) return null;

            var previewSettings = (await _settings.LoadSettingsAsync()).Clone();

            ApplyLiveSessionState(previewSettings);
            previewSettings.IsSystemProxyEnabled = IsSystemProxyEnabled;
            // Routing region belongs to Personalize, not this toolbar. Callers that have a
            // not-yet-saved selection pass it; the rest get the persisted value.
            if (routingRegion is not null)
                previewSettings.RoutingRegion = routingRegion;

            return (await BuildForNextStartAsync(server, previewSettings, previewSettings.IsTunMode)).Json;
        }

        /// <summary>
        /// Overlays the toolbar state, which can be ahead of the persisted settings, onto
        /// <paramref name="settings"/>. Start, reapply and preview all use it, so they can't disagree.
        ///
        /// IsSystemProxyEnabled is left out on purpose: the builder never reads it, and SetProxyMode is
        /// its only persisted writer, so a jump-list cold start can switch it on for one session
        /// without replacing the saved mode.
        /// </summary>
        /// <param name="tunMode">For callers that captured one value for a whole sequence: the user can
        /// toggle the live property mid-start.</param>
        private void ApplyLiveSessionState(AppSettings settings, bool? tunMode = null)
        {
            settings.LocalMixedPort      = LocalPort;
            settings.AllowLanConnections = AllowLanConnections;
            settings.RoutingMode         = RoutingMode;
            settings.IsTunMode           = tunMode ?? IsTunMode;
        }

        /// <summary>
        /// Points the system proxy at the port the built config listens on. Null means the config has
        /// no socks/http inbound, so the registry is left alone.
        /// </summary>
        private void ApplySystemProxy(int? port)
        {
            if (!IsSystemProxyEnabled) return;

            if (port is null)
            {
                Debug.WriteLine(
                    "[ControlPanel] System proxy not set: the config exposes no socks/http inbound on a fixed port.");
                return;
            }

            SystemProxyService.SetProxy("127.0.0.1", port.Value);
        }

        /// <summary>
        /// Builds the config for the next start, from the config profile when the one for
        /// <paramref name="tunMode"/> is enabled. Start, reapply and preview all go through here, so
        /// none of them can skip the profile lookup.
        /// </summary>
        private async Task<BuiltXrayConfig> BuildForNextStartAsync(
            ServerEntry server, AppSettings settings, bool tunMode)
        {
            var profileJson = await _profiles.LoadActiveAsync(settings, tunMode);
            // Picked per build rather than fixed, so it cannot collide with whatever else the
            // machine runs. Previews get one too and so show the api section a start writes.
            return XrayConfigBuilder.Build(
                server, settings, LoopbackPort.PickFree(), GetAllServers(), profileJson);
        }

        private async Task HandleStartStopFailureAsync(Exception ex)
        {
            Debug.WriteLine($"[ControlPanel] Start/stop failed: {ex}");

            if (_xray.IsRunning)
            {
                await _xray.StopAsync();
            }

            SystemProxyService.ClearProxy();
            ClearActiveSession();
            await _dialogs.ShowErrorAsync(L.Error_StartFailed, ex.Message);
        }

        /// <summary>
        /// Rebuilds the config from persisted settings and restarts xray on the live node, not the
        /// selected one. No-op when not running. In TUN mode the whole session is rebuilt, see
        /// <see cref="ReapplyTunSessionAsync"/>.
        /// </summary>
        public async Task ReapplyRoutingAsync()
        {
            if (!IsRunning) return;
            if (_activeServer is null) return;

            await _reapplyLock.WaitAsync();
            try
            {
                var activeServer = _activeServer;
                if (!IsRunning || activeServer is null) return;

                if (IsTunMode)
                {
                    await ReapplyTunSessionAsync(activeServer);
                    return;
                }

                IsReapplying = true;
                try
                {
                    var settings = await _settings.LoadSettingsAsync();
                    ApplyLiveSessionState(settings);

                    var built = await BuildForNextStartAsync(activeServer, settings, settings.IsTunMode);

                    var ok = await _xray.StartAsync(built);
                    if (!ok)
                    {
                        var detail = string.IsNullOrEmpty(_xray.LastError)
                            ? L.Error_XrayReapplyFailed
                            : _xray.LastError;
                        await HandleReapplyFailureAsync(detail);
                        return;
                    }

                    _activeLocalProxyPort = built.SystemProxyPort;
                    ApplySystemProxy(built.SystemProxyPort);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ControlPanel] Reapply failed: {ex}");
                    await HandleReapplyFailureAsync(ex.Message);
                }
                finally
                {
                    IsReapplying = false;
                }
            }
            finally
            {
                _reapplyLock.Release();
            }
        }

        /// <summary>
        /// The TUN counterpart of the restart in <see cref="ReapplyRoutingAsync"/>: the stop and start
        /// a node switch runs, on the live node. xray owns the TUN routes, so the fresh session
        /// re-creates the adapter and its routes.
        ///
        /// Unlike a switch it does not call <see cref="ClearActiveSession"/>, so IsRunning stays true
        /// throughout: flipping it would read as a fresh connect to MainViewModel and rerun the AI
        /// probes, the update check and the Jump List record. Only a failed start clears the session.
        /// Caller holds _reapplyLock.
        /// </summary>
        private async Task ReapplyTunSessionAsync(ServerEntry activeServer)
        {
            IsReapplying = true;
            try
            {
                await CleanupTunStateAsync();
                await _xray.StopAsync();
                if (!await StartSelectedServerAsync(activeServer))
                    ClearActiveSession();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ControlPanel] TUN reapply failed: {ex}");
                await HandleStartStopFailureAsync(ex);
            }
            finally
            {
                IsReapplying = false;
            }
        }

        /// <summary>xray is already stopped when this runs. Caller holds _reapplyLock.</summary>
        private async Task HandleReapplyFailureAsync(string detail)
        {
            try
            {
                if (_xray.IsRunning) await _xray.StopAsync();
            }
            catch (Exception ex) { Debug.WriteLine($"[ControlPanel] Stop after reapply failure: {ex.Message}"); }

            // Proxy mode only: a TUN reapply fails through the switch path's handler instead.
            SystemProxyService.ClearProxy();

            ClearActiveSession();

            await _dialogs.ShowErrorAsync(L.Error_ReapplyFailed, detail);
        }



        /// <summary>Returns false, after telling the user, when wintun.dll is missing.</summary>
        private async Task<bool> RunTunPreflightAsync()
        {
            if (!_tunService.IsWintunAvailable())
            {
                await _dialogs.ShowErrorAsync(L.Tun_PreflightErrorTitle,
                    Loc.Format("Tun_WintunNotFound", _tunService.GetExpectedWintunPath()));
                return false;
            }

            await Task.Run(_tunService.ResetTunDnsServers);
            SystemProxyService.ClearProxy();
            return true;
        }

        /// <summary>
        /// Synchronous on purpose: CleanupTunOnExit runs it inline, in an elevation handoff against an
        /// 800 ms self-kill. Interactive callers wrap it in Task.Run: the in-process cleanup is quick,
        /// but the netsh batch used otherwise can take 5 s, or wait on a UAC prompt.
        /// </summary>
        private void CleanupTunRoutesSafely()
        {
            var serverHost = ResolveTunServerHostForCleanup();
            if (string.IsNullOrWhiteSpace(serverHost)) return;
            try
            {
                _tunService.CleanupTunRoutes(serverHost);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TUN] 清理路由失败: {ex.Message}");
            }
            finally
            {
                _currentTunServerHost = null;
            }
        }

        private string? ResolveTunServerHostForCleanup()
        {
            if (!string.IsNullOrWhiteSpace(_currentTunServerHost))
                return _currentTunServerHost;

            try
            {
                return _settings.LoadSettingsAsync().GetAwaiter().GetResult().LastTunServerHost;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TUN] 读取持久化 TUN 服务器主机失败: {ex.Message}");
                return null;
            }
        }

        private async Task CleanupPersistedTunRoutesAsync(AppSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.LastTunServerHost))
                return;

            await Task.Run(CleanupTunRoutesSafely);
            settings.LastTunServerHost = null;
            await TrySaveSettingsAsync(settings, "clear persisted TUN routes");
        }

        private async Task CleanupTunStateAsync()
        {
            await Task.Run(CleanupTunRoutesSafely);

            var settings = await _settings.LoadSettingsAsync();
            // Proxy-mode stops and switches come through here too, with nothing to clear.
            if (settings is { IsTunMode: false, LastTunServerHost: null }) return;

            settings.IsTunMode = false;
            settings.LastTunServerHost = null;
            await TrySaveSettingsAsync(settings, "clear TUN state");
        }

        /// <summary>For app exit. <paramref name="fastShutdown"/> skips whatever could prompt for
        /// elevation, and leaves the persisted TUN state alone.</summary>
        public void CleanupTunOnExit(bool fastShutdown = false)
        {
            if (fastShutdown)
            {
                CleanupCurrentTunRoutesWithoutElevation();
                return;
            }

            CleanupTunRoutesSafely();

            try
            {
                var settings = _settings.LoadSettingsAsync().GetAwaiter().GetResult();
                settings.IsTunMode = false;
                settings.LastTunServerHost = null;
                TrySaveSettingsAsync(settings, "persist shutdown cleanup").GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TUN] 退出时保存 TUN 状态失败: {ex.Message}");
            }
        }

        private void CleanupCurrentTunRoutesWithoutElevation()
        {
            if (string.IsNullOrWhiteSpace(_currentTunServerHost))
                return;

            if (!AdminHelper.IsAdministrator())
            {
                _currentTunServerHost = null;
                return;
            }

            try
            {
                _tunService.CleanupTunRoutes(_currentTunServerHost);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TUN] 关机快速清理路由失败: {ex.Message}");
            }
            finally
            {
                _currentTunServerHost = null;
            }
        }

        // ── TUN mode toggle ───────────────────────────────────────────────────

        [ObservableProperty]
        public partial bool IsTunMode { get; set; }

        public string TunModeText => IsTunMode ? "On" : "Off";

        /// <summary>
        /// Whether the proxy mode can be toggled. Not during a TUN session: the adapter captures all
        /// traffic and the system proxy is cleared, so the choice has nothing to act on.
        /// </summary>
        public bool IsModeToggleEnabled => !IsReapplying && !(IsRunning && IsTunMode);

        /// <summary>Disabled while running: changing TUN means restarting xray and updating the network
        /// stack.</summary>
        public bool IsTunToggleEnabled => !IsRunning && !IsReapplying;

        /// <summary>
        /// True when the next start runs a hand-written config profile. The slot follows the TUN
        /// toggle, so this flips with the mode.
        /// </summary>
        public bool IsCustomConfigActive => IsTunMode ? _useTunConfigProfile : _useProxyConfigProfile;

        /// <summary>Gate for the gear-menu items a config profile owns (local port, routing mode, custom
        /// rules, DNS): left clickable, they would report settings xray never sees. Unlike the proxy
        /// mode they stay live in a running TUN session, which ReapplyRoutingAsync rebuilds.</summary>
        public bool IsBuiltInConfigEnabled => !IsReapplying && !IsCustomConfigActive;

        /// <summary>Pushed in at startup and whenever the profile editor saves.</summary>
        public void ApplyConfigProfileState(bool useTunProfile, bool useProxyProfile)
        {
            _useTunConfigProfile   = useTunProfile;
            _useProxyConfigProfile = useProxyProfile;
            NotifyConfigProfileStateChanged();
        }

        private void NotifyConfigProfileStateChanged()
        {
            OnPropertyChanged(nameof(IsCustomConfigActive));
            OnPropertyChanged(nameof(IsBuiltInConfigEnabled));
            OnPropertyChanged(nameof(RoutingModeText));
        }

        partial void OnIsTunModeChanged(bool value)
        {
            OnPropertyChanged(nameof(TunModeText));
            // The active slot follows the mode, so the custom-config gates move with it.
            NotifyConfigProfileStateChanged();
            OnPropertyChanged(nameof(IsModeToggleEnabled));
            if (!_isTunInternalUpdate)
                _ = HandleTunToggleAsync(value);
        }

        /// <summary>
        /// Unelevated, turning TUN on puts the toggle back and asks for confirmation, then restarts the
        /// app as administrator.
        /// </summary>
        private async Task HandleTunToggleAsync(bool wantEnable)
        {
            if (!wantEnable || AdminHelper.IsAdministrator())
                return;

            _isTunInternalUpdate = true;
            IsTunMode = false;
            _isTunInternalUpdate = false;

            var appSettings = await _settings.LoadSettingsAsync();
            if (!await _dialogs.ShowTunConfirmationDialogAsync(appSettings)) return;

            await TrySaveSettingsAsync(appSettings, "TUN mode settings save");

            RestartAsAdmin("--tun");
        }

        private static void RestartAsAdmin(string arguments)
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath)) return;
                var currentPid = Environment.ProcessId;
                var restartArguments = string.IsNullOrWhiteSpace(arguments)
                    ? $"--parent-pid={currentPid}"
                    : $"{arguments} --parent-pid={currentPid}";

                Process.Start(new ProcessStartInfo
                {
                    FileName       = exePath,
                    Arguments      = restartArguments,
                    UseShellExecute = true,
                    Verb           = "runas"
                })?.Dispose();

                _ = Task.Run(async () =>
                {
                    await Task.Delay(800);
                    try
                    {
                        Process.GetCurrentProcess().Kill();
                    }
                    catch
                    {
                        // ignored
                    }
                });

                if (Application.Current is App app)
                {
                    app.RequestShutdown("Restart as administrator");
                }
                else
                {
                    Environment.Exit(0);
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // The user clicked "No" in the UAC dialog.
                Debug.WriteLine("[TUN] 用户取消了管理员授权");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TUN] 以管理员身份重启失败: {ex.Message}");
            }
        }

        /// <summary>Sets the TUN toggle without the elevation check or its dialogs.</summary>
        public void SetTunEnabledSilently(bool value)
        {
            _isTunInternalUpdate = true;
            IsTunMode = value;
            _isTunInternalUpdate = false;
        }

        // ── Local port ────────────────────────────────────────────────────────

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(LocalPortText))]
        public partial int LocalPort { get; set; } = 16890;

        [ObservableProperty]
        public partial bool AllowLanConnections { get; set; }

        public string LocalPortText => $":{LocalPort}";

        [RelayCommand]
        private async Task EditLocalPort()
        {
            var result = await _dialogs.ShowEditPortDialogAsync(LocalPort, AllowLanConnections);
            if (result is not { } next || next == (LocalPort, AllowLanConnections)) return;

            (LocalPort, AllowLanConnections) = next;
            var settings = await _settings.LoadSettingsAsync();
            settings.LocalMixedPort = LocalPort;
            settings.AllowLanConnections = AllowLanConnections;
            await TrySaveSettingsAsync(settings, "persist local port");

            if (!IsRunning) return;
            try { await ReapplyRoutingAsync(); }
            catch (Exception ex) { Debug.WriteLine($"[ControlPanel] Reapply after port/LAN change failed: {ex.Message}"); }
        }

        // ── Logs ──────────────────────────────────────────────────────────────

        [RelayCommand]
        private void ShowLogs() => ShowLogsRequested?.Invoke(this, EventArgs.Empty);

        [RelayCommand]
        private void ShowPersonalize() => ShowPersonalizeRequested?.Invoke(this, EventArgs.Empty);

        [RelayCommand]
        private void ShowCustomRules()
        {
            var vm = new CustomRulesViewModel(
                _settings,
                _xray,
                _dialogs,
                IsTunMode,
                ReapplyRoutingAsync);
            ShowCustomRulesRequested?.Invoke(this, vm);
        }

        [RelayCommand]
        private void ShowConfigProfiles()
        {
            var vm = new ConfigProfileViewModel(
                _settings, _profiles, _dialogs, () => BuildSelectedConfigPreviewAsync());

            vm.ProfileStateChanged += (_, state) =>
                ApplyConfigProfileState(state.UseTunProfile, state.UseProxyProfile);

            ShowConfigProfilesRequested?.Invoke(this, new ConfigProfileRequest(vm, IsTunMode));
        }

        [RelayCommand]
        private async Task ShowDnsSettings()
        {
            var s = await _settings.LoadSettingsAsync();
            var saved = await _dialogs.ShowDnsSettingsDialogAsync(s, IsTunMode);
            if (!saved) return;

            await TrySaveSettingsAsync(s, "persist DNS settings");

            if (IsRunning)
            {
                try { await ReapplyRoutingAsync(); }
                catch (Exception ex) { Debug.WriteLine($"[ControlPanel] Reapply after DNS change failed: {ex.Message}"); }
            }
        }

        // ── Routing mode ──────────────────────────────────────────────────────

        /// <summary>Business code, "smart" | "global": what settings.json stores and XAML
        /// CommandParameters match. For display, bind to <see cref="RoutingModeText"/>.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(RoutingModeText))]
        public partial string RoutingMode { get; set; } = "smart";

        /// <summary>Localized display string for the status bar / mini view. A config profile
        /// owns routing outright, so neither built-in mode describes what is running.</summary>
        public string RoutingModeText =>
            IsCustomConfigActive     ? L.ControlPanel_RoutingCustom :
            RoutingMode == "global"  ? L.ControlPanel_RoutingGlobal :
                                       L.ControlPanel_RoutingSmart;

        [RelayCommand]
        private async Task SetRoutingMode(string mode)
        {
            // Clicking the selected radio again must not restart xray.
            if (mode == RoutingMode) return;

            RoutingMode = mode;
            var s = await _settings.LoadSettingsAsync();
            s.RoutingMode = mode;
            await TrySaveSettingsAsync(s, "persist routing mode");

            if (IsRunning)
            {
                try { await ReapplyRoutingAsync(); }
                catch (Exception ex) { Debug.WriteLine($"[ControlPanel] Reapply routing failed: {ex.Message}"); }
            }
        }

        // ── Proxy mode ────────────────────────────────────────────────────────

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsGlobalProxyChecked))]
        [NotifyPropertyChangedFor(nameof(IsNoTakeoverChecked))]
        public partial bool IsSystemProxyEnabled { get; set; } = true;

        public bool IsGlobalProxyChecked => IsSystemProxyEnabled;
        public bool IsNoTakeoverChecked  => !IsSystemProxyEnabled;

        [RelayCommand]
        private async Task SetProxyMode(string mode)
        {
            // Business code: "system" = take over WinINet system proxy, "manual" = leave
            // registry alone (user wires their apps to the local SOCKS port themselves).
            var want = mode == "system";
            var changed = want != IsSystemProxyEnabled;
            var s = await _settings.LoadSettingsAsync();

            // Clicking the selected radio again changes nothing, unless a jump-list cold start
            // switched the mode on without saving it: this pick is the user's own and gets saved.
            if (!changed && want == s.IsSystemProxyEnabled) return;

            IsSystemProxyEnabled = want;
            s.IsSystemProxyEnabled = IsSystemProxyEnabled;
            await TrySaveSettingsAsync(s, "persist proxy mode");

            // The system proxy lives in the registry, not in the xray config: nothing to reapply.
            if (changed && IsRunning && !IsTunMode)
            {
                if (IsSystemProxyEnabled)
                    ApplySystemProxy(_activeLocalProxyPort);
                else
                    SystemProxyService.ClearProxy();
            }
        }


        // ── Theme ─────────────────────────────────────────────────────────────

        public void InitializePersonalize(AppSettings settings)
        {
            ProtocolColorStore.LoadFrom(settings);
            GlobalHotkeyStore.LoadFrom(settings);

            var theme = settings.ThemeSetting switch
            {
                "Light"  => ElementTheme.Light,
                "Dark"   => ElementTheme.Dark,
                _        => ElementTheme.Default
            };

            ThemeHelper.ApplyTheme(theme);
            ThemeHelper.ApplyBackdrop(settings.BackdropSetting ?? "Mica");
        }

        private async Task TrySaveSettingsAsync(AppSettings settings, string scenario)
        {
            try
            {
                // ConfigureAwait(false) is load-bearing: CleanupTunOnExit blocks the UI
                // thread in GetResult() on this method (exit/crash paths), so resuming
                // the continuation on the dispatcher would deadlock the process.
                if (!await _settings.SaveSettingsAsync(settings).ConfigureAwait(false))
                    Debug.WriteLine($"[Settings] Refused to {scenario}: settings.json did not parse.");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Settings] Failed to {scenario}: {ex.Message}");
            }
        }

        // ── App update notification ───────────────────────────────────────────────

        /// <summary>True iff a newer release was found at startup. Drives the gear
        /// button's yellow dot and the update menu item.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UpdateBadgeVisibility))]
        [NotifyPropertyChangedFor(nameof(UpdateMenuText))]
        public partial bool IsUpdateAvailable { get; private set; }

        public Visibility UpdateBadgeVisibility => IsUpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
        public string     UpdateMenuText        => Loc.Format("ControlPanel_UpdateFound", _availableUpdate?.NewVersion);

        /// <summary>A null <paramref name="info"/> clears the notice, e.g. after a failed update
        /// attempt. <paramref name="notes"/> go on the confirm dialog; empty means none.</summary>
        public void SetAvailableUpdate(UpdateInfo? info, IReadOnlyList<string> notes)
        {
            _availableUpdate = info;
            _availableUpdateNotes = notes;
            IsUpdateAvailable = info is not null;
        }

        [RelayCommand]
        private async Task UpdateAppAsync()
        {
            var info = _availableUpdate;
            if (info is null) return;

            if (!await _dialogs.ShowUpdateConfirmDialogAsync(info.NewVersion, _availableUpdateNotes))
                return;

            // Route the download through xray when it's running so users behind GFW
            // can still reach github.com / objects.githubusercontent.com.
            var proxy = ActiveLocalProxyUrl;

            UpdateStaging? staging = null;
            try
            {
                await _dialogs.ShowProgressBarDialogAsync(L.Update_Updating,
                    async (progress, ct) =>
                    {
                        staging = await _update.DownloadVerifyAndExtractAsync(info, proxy, progress, ct);
                    });
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
            {
                // User cancel — silent.
                return;
            }
            catch (Exception ex)
            {
                await _dialogs.ShowErrorAsync(L.Error_UpdateFailed, ex.Message);
                return;
            }

            if (staging is null) return;

            // Start the updater first; it waits for our PID to exit. The normal
            // interactive stop path can block on route/process cleanup, so update
            // handoff uses the bounded shutdown cleanup instead.
            try
            {
                _update.LaunchUpdater(staging);
            }
            catch (Exception ex)
            {
                await _dialogs.ShowErrorAsync(L.Error_UpdateFailed, Loc.Format("Error_UpdaterLaunchFailed", ex.Message));
                return;
            }

            if (Application.Current is App app)
                app.RequestShutdown("Updater handoff", fastShutdown: true);
            else
            {
                SystemProxyService.ClearProxy();
                _xray.StopForShutdown();
                CleanupTunOnExit(fastShutdown: true);
                Environment.Exit(0);
            }
        }
    }
}
