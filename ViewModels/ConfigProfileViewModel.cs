using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    /// <summary>
    /// Backs the config-profile window: two fixed slots (TUN and system proxy), each running either
    /// the generated config or a hand-written profile. Save is the only path that writes. It checks
    /// JSON syntax and the profile contract; whether the core accepts the config only shows on the
    /// next connect.
    /// </summary>
    public partial class ConfigProfileViewModel : ObservableObject
    {
        private readonly SettingsService _settings;
        private readonly ConfigProfileStore _profiles;
        private readonly IDialogService _dialogs;

        /// <summary>The hosting window's root, so error dialogs open on that window.</summary>
        public Func<XamlRoot?>? GetXamlRoot { get; set; }

        /// <summary>Returns the config the selected node would run next, or null when nothing
        /// is selected.</summary>
        private readonly Func<Task<string?>> _buildConfigPreviewAsync;

        public event EventHandler? CloseRequested;

        /// <summary>Raised when the profiles folder is opened, so the window knows an external
        /// edit may be coming and can re-read the file when it comes back to the foreground.</summary>
        public event EventHandler? FolderOpened;

        /// <summary>Raised after a save commits, so ControlPanelViewModel can re-gate the menu
        /// items a profile takes ownership of.</summary>
        public event EventHandler<ConfigProfileState>? ProfileStateChanged;

        public readonly record struct ConfigProfileState(bool UseTunProfile, bool UseProxyProfile);

        public ConfigProfileViewModel(
            SettingsService settings,
            ConfigProfileStore profiles,
            IDialogService dialogs,
            Func<Task<string?>> buildConfigPreviewAsync)
        {
            _settings = settings;
            _profiles = profiles;
            _dialogs = dialogs;
            _buildConfigPreviewAsync = buildConfigPreviewAsync;
            EditorText = string.Empty;
        }

        // ── Slot selection ────────────────────────────────────────────────────

        // In the order the Segmented declares its items.
        private const int ProxySlotIndex = 0;
        private const int TunSlotIndex = 1;

        /// <summary>The slot on show; an index because it binds to Segmented.SelectedIndex.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsTunSlot))]
        public partial int SelectedSlotIndex { get; private set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEdit))]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(ResetToDefaultCommand), nameof(PreviewCommand), nameof(OpenFolderCommand))]
        public partial bool IsBusy { get; private set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEdit))]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(ResetToDefaultCommand), nameof(PreviewCommand), nameof(OpenFolderCommand))]
        public partial bool IsLoaded { get; private set; }

        public bool CanEdit => IsLoaded && !IsBusy;

        public bool IsTunSlot => SelectedSlotIndex == TunSlotIndex;

        /// <summary>Whether the shown slot runs its profile instead of the generated config.
        /// Committed by Save, not on toggle, so enabling always passes validation first.</summary>
        [ObservableProperty]
        public partial bool IsProfileEnabled { get; set; }

        partial void OnIsProfileEnabledChanged(bool value) => IsDirty = true;

        /// <summary>Commit the selected slot together with its content, after any discard
        /// confirmation and file read. The picker cannot write an index back during loading.</summary>
        public Task SwitchSlotAsync(int slotIndex)
        {
            if (slotIndex is not (ProxySlotIndex or TunSlotIndex) || slotIndex == SelectedSlotIndex)
                return Task.CompletedTask;

            return RunBusyAsync(async () =>
            {
                if (IsDirty && !await ConfirmDiscardAsync()) return;
                await LoadSlotAsync(slotIndex);
            });
        }

        // ── Editor state ──────────────────────────────────────────────────────

        [ObservableProperty]
        public partial string EditorText { get; set; }

        partial void OnEditorTextChanged(string value) => IsDirty = true;

        [ObservableProperty]
        public partial bool IsDirty { get; private set; }

        [ObservableProperty]
        public partial bool IsValidationOpen { get; private set; }

        [ObservableProperty]
        public partial string ValidationMessage { get; private set; } = string.Empty;

        [ObservableProperty]
        public partial InfoBarSeverity ValidationSeverity { get; private set; }

        // ── Load ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Opens on the current mode's slot, the config the user is about to run. The picker's
        /// temporary selection during initialization can't change it.
        /// </summary>
        public void SetInitialSlot(bool tunSlot) =>
            SelectedSlotIndex = tunSlot ? TunSlotIndex : ProxySlotIndex;

        public Task LoadAsync() => RunBusyAsync(() => LoadSlotAsync(SelectedSlotIndex));

        private async Task LoadSlotAsync(int slotIndex)
        {
            var tunSlot = slotIndex == TunSlotIndex;
            ClearValidation();
            string text;
            bool enabled = false;
            try
            {
                var settings = await _settings.LoadSettingsAsync();
                enabled = tunSlot ? settings.UseTunConfigProfile : settings.UseProxyConfigProfile;
                // No file yet: seed with the generated config for this mode so the user starts
                // from something that already works rather than a blank page.
                text = await _profiles.ReadAsync(tunSlot)
                       ?? XrayConfigBuilder.BuildProfileTemplate(settings, tunSlot);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigProfile] Load slot failed: {ex}");
                text = string.Empty;
                ShowError(L.ConfigProfile_LoadFailed);
            }

            EditorText = text;
            IsProfileEnabled = enabled;
            SelectedSlotIndex = slotIndex;

            // The assignments above flagged the editor dirty.
            IsDirty = false;
            IsLoaded = true;
        }

        // ── Commands ──────────────────────────────────────────────────────────

        [RelayCommand(CanExecute = nameof(CanEdit))]
        private Task Save() => RunBusyAsync(SaveCoreAsync);

        private async Task SaveCoreAsync()
        {
            var tunSlot = IsTunSlot;
            var result = ConfigProfileJson.Validate(EditorText, tunSlot);

            if (!result.IsValid)
            {
                ShowError(DescribeError(result));
                return;
            }

            ConfigProfileState state;
            try
            {
                // The user's own text, not a reserialization, so their formatting survives.
                await _profiles.WriteAsync(tunSlot, EditorText);

                var settings = await _settings.LoadSettingsAsync();
                if (tunSlot) settings.UseTunConfigProfile = IsProfileEnabled;
                else settings.UseProxyConfigProfile = IsProfileEnabled;

                if (!await _settings.SaveSettingsAsync(settings))
                {
                    await ShowDialogErrorAsync(L.ConfigProfile_SaveFailedTitle, L.ConfigProfile_SettingsUnwritable);
                    return;
                }

                state = new ConfigProfileState(
                    settings.UseTunConfigProfile, settings.UseProxyConfigProfile);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigProfile] Save failed: {ex}");
                await ShowDialogErrorAsync(L.ConfigProfile_SaveFailedTitle, ex.Message);
                return;
            }

            IsDirty = false;
            ProfileStateChanged?.Invoke(this, state);

            // Saving with the switch off writes the file but changes nothing about what runs.
            var saved = IsProfileEnabled ? L.ConfigProfile_Saved : L.ConfigProfile_SavedInactive;

            // Warnings don't block the save, so the bar has to say it was written as well.
            var warnings = DescribeWarnings(result.Warnings);
            if (warnings is null) ShowInfo(saved);
            else ShowWarning($"{saved} {warnings}");
        }

        [RelayCommand(CanExecute = nameof(CanEdit))]
        private Task ResetToDefault() => RunBusyAsync(ResetToDefaultCoreAsync);

        private async Task ResetToDefaultCoreAsync()
        {
            if (!await _dialogs.ShowConfirmationAsync(
                    L.ConfigProfile_ResetTitle, L.ConfigProfile_ResetMsg,
                    xamlRoot: GetXamlRoot?.Invoke()))
                return;

            var settings = await _settings.LoadSettingsAsync();
            EditorText = XrayConfigBuilder.BuildProfileTemplate(settings, IsTunSlot);
            ClearValidation();
        }

        [RelayCommand(CanExecute = nameof(CanEdit))]
        private async Task Preview()
        {
            // The preview builds from what is on disk, so unsaved edits would not appear in it.
            if (IsDirty)
            {
                await ShowDialogErrorAsync(L.ConfigProfile_PreviewStaleTitle, L.ConfigProfile_PreviewStaleMsg);
                return;
            }

            try
            {
                var configJson = await _buildConfigPreviewAsync();
                if (configJson is null)
                {
                    await ShowDialogErrorAsync(L.ConfigProfile_PreviewTitle, L.ConfigProfile_PreviewNoServer);
                    return;
                }

                Directory.CreateDirectory(AppPaths.LocalAppDataDir);
                await File.WriteAllTextAsync(AppPaths.XrayConfigPreviewPath, configJson);

                Process.Start(new ProcessStartInfo
                {
                    FileName = AppPaths.XrayConfigPreviewPath,
                    UseShellExecute = true,
                })?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigProfile] Preview failed: {ex}");
                await ShowDialogErrorAsync(L.ConfigProfile_PreviewTitle, ex.Message);
            }
        }

        [RelayCommand(CanExecute = nameof(CanEdit))]
        private void OpenFolder()
        {
            ConfigProfileStore.OpenFolder();
            FolderOpened?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Re-reads the current slot after the user edited the file outside the app. With unsaved
        /// changes in the editor too, it only reports the conflict and leaves the choice to the user.
        /// </summary>
        public async Task ReloadFromDiskAsync()
        {
            if (IsDirty)
            {
                ShowWarning(L.ConfigProfile_ExternalChangeWarning);
                return;
            }

            await LoadAsync();
        }

        [RelayCommand]
        private async Task Close()
        {
            if (!await ConfirmCloseAsync()) return;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Called by the window when the user closes it from the title bar.</summary>
        public Task<bool> ConfirmCloseAsync() => IsBusy
            ? Task.FromResult(false)
            : IsDirty ? ConfirmDiscardAsync() : Task.FromResult(true);

        // ── Helpers ───────────────────────────────────────────────────────────

        private Task<bool> ConfirmDiscardAsync() =>
            _dialogs.ShowConfirmationAsync(
                L.ConfigProfile_DiscardTitle, L.ConfigProfile_DiscardMsg, isDanger: true,
                xamlRoot: GetXamlRoot?.Invoke());

        private async Task RunBusyAsync(Func<Task> operation)
        {
            if (IsBusy) return;
            IsBusy = true;
            try { await operation(); }
            finally { IsBusy = false; }
        }

        private Task ShowDialogErrorAsync(string title, string message) =>
            _dialogs.ShowErrorAsync(title, message, GetXamlRoot?.Invoke());

        private void ShowError(string message) => SetValidation(message, InfoBarSeverity.Error);
        private void ShowWarning(string message) => SetValidation(message, InfoBarSeverity.Warning);
        private void ShowInfo(string message) => SetValidation(message, InfoBarSeverity.Success);

        private void SetValidation(string message, InfoBarSeverity severity)
        {
            ValidationMessage = message;
            ValidationSeverity = severity;
            IsValidationOpen = true;
        }

        private void ClearValidation() => IsValidationOpen = false;

        private static string DescribeError(ConfigProfileResult result) => result.Error switch
        {
            ConfigProfileError.Empty => L.ConfigProfile_ErrEmpty,
            ConfigProfileError.RootMustBeObject => L.ConfigProfile_ErrRootMustBeObject,
            ConfigProfileError.OutboundsNotAllowed => L.ConfigProfile_ErrOutboundsNotAllowed,
            ConfigProfileError.InboundsMissing => L.ConfigProfile_ErrInboundsMissing,
            ConfigProfileError.TunInboundMissing => L.ConfigProfile_ErrTunInboundMissing,
            ConfigProfileError.TunInboundNotAllowed => L.ConfigProfile_ErrTunInboundNotAllowed,
            ConfigProfileError.TunInterfaceNameMismatch =>
                Loc.Format("ConfigProfile_ErrTunNameMismatch", XrayConfigConstants.TunInterfaceName),
            // InvalidJson is the only kind left, and it always carries the parser's own message.
            _ => result.Detail!,
        };

        private static string? DescribeWarnings(ConfigProfileWarning warnings)
        {
            if (warnings == ConfigProfileWarning.None) return null;

            var parts = new System.Collections.Generic.List<string>(3);
            if (warnings.HasFlag(ConfigProfileWarning.NoSystemProxyInbound))
                parts.Add(L.ConfigProfile_WarnNoSystemProxyInbound);
            if (warnings.HasFlag(ConfigProfileWarning.NoAutoSystemRouting))
                parts.Add(L.ConfigProfile_WarnNoAutoSystemRouting);
            if (warnings.HasFlag(ConfigProfileWarning.UnknownOutboundTag))
                parts.Add(Loc.Format(
                    "ConfigProfile_WarnUnknownOutboundTag",
                    string.Join(", ", ConfigProfileJson.InjectedOutboundTags)));

            return string.Join(" ", parts);
        }
    }
}
