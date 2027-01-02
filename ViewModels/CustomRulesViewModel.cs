using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    /// <param name="isTunMode">The live toggle, not <c>settings.IsTunMode</c>, which lags it until the
    /// next connect.</param>
    public partial class CustomRulesViewModel(
        SettingsService settings,
        XrayService xray,
        IDialogService dialogs,
        bool isTunMode,
        Func<Task>? reapplyRouting) : ObservableObject
    {
        public ObservableCollection<CustomRoutingRule> Rules { get; } = [];

        /// <summary>True, iff current RoutingMode is "smart". UI shows a banner when false.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(NotEffectiveVisibility))]
        [NotifyPropertyChangedFor(nameof(TunNoteVisibility))]
        [NotifyPropertyChangedFor(nameof(IsDomainStrategyEnabled))]
        public partial bool IsEffectiveNow { get; private set; }

        // Direct Visibility binding — avoids converter lookup in Window root.
        public Visibility NotEffectiveVisibility => IsEffectiveNow ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Where traffic goes that no custom rule matches, read-only: the region's built-in rules, or
        /// AdvancedRouting if settings.json has one. In global mode, the one rule there is.
        /// </summary>
        [ObservableProperty]
        public partial IReadOnlyList<RoutingRuleRow> BaseRules { get; private set; } = [];

        [ObservableProperty]
        public partial string BaseRulesTitle { get; private set; } = string.Empty;

        [ObservableProperty]
        public partial Visibility RestoreVisibility { get; private set; } = Visibility.Collapsed;

        /// <summary>The switch of TUN mode's UDP 443 rule, which has a row of its own above
        /// <see cref="BaseRules"/>.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TunNoteVisibility))]
        public partial bool IsTunQuicBlocked { get; set; } = true;

        public Visibility TunQuicVisibility => isTunMode ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The note on match order. Without the block, rules match in the order listed.</summary>
        public Visibility TunNoteVisibility =>
            isTunMode && IsTunQuicBlocked && IsEffectiveNow ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Smart mode's domainStrategy: AdvancedRouting's own, or else the built-in rules'. Null if
        /// AdvancedRouting can't be read.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDomainStrategyEnabled))]
        public partial string? DomainStrategy { get; set; }

        public bool IsDomainStrategyEnabled => IsEffectiveNow && DomainStrategy is not null;

        /// <summary>settings.json doesn't parse right now, so what shows isn't its current content.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(FileInvalidVisibility))]
        public partial bool IsFileInvalid { get; private set; }

        public Visibility FileInvalidVisibility => IsFileInvalid ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>settings.json changed outside the app while this window had unsaved edits, so the
        /// display was kept and the user can either reload or save over it.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ExternalChangeVisibility))]
        public partial bool IsExternalChangePending { get; private set; }

        public Visibility ExternalChangeVisibility =>
            IsExternalChangePending ? Visibility.Visible : Visibility.Collapsed;

        // Set by RestoreBuiltInRules; Save then drops AdvancedRouting.
        private bool _restoreBuiltInRules;

        private AppSettings? _shown;
        // _shown as it was loaded: what differs from this copy was edited here.
        private AppSettings _loaded = new();

        private Task _activeLoad = Task.CompletedTask;
        private bool _isSaving;
        private bool _isRuleDialogOpen;

        private bool AreRulesEdited => RulesJson(Rules) != RulesJson(_loaded.CustomRules ?? []);
        private bool IsTunQuicEdited => IsTunQuicBlocked != _loaded.TunQuicBlockEnabled;
        private bool IsDomainStrategyEdited => DomainStrategy != ReadDomainStrategy(_loaded);

        // An open dialog counts as well: a reload would replace the rule it is editing.
        private bool HasUnsavedEdits =>
            _isRuleDialogOpen
            || _restoreBuiltInRules
            || AreRulesEdited
            || IsTunQuicEdited
            || IsDomainStrategyEdited;

        // Through JSON, as in AppSettings.Clone, so a field added later can't be missed.
        private static string RulesJson(IEnumerable<CustomRoutingRule> rules) =>
            JsonSerializer.Serialize([.. rules], AppJsonSerializerContext.Default.ListCustomRoutingRule);

        /// <summary>Opens AddRuleDialog, blank for null, otherwise editing the given rule. Returns null if
        /// it was cancelled.</summary>
        public Func<CustomRoutingRule?, Task<CustomRoutingRule?>>? ShowRuleDialogAsync { get; set; }

        public event EventHandler? CloseRequested;

        /// <summary>The hosting window's root, so error dialogs open on that window.</summary>
        public Func<XamlRoot?>? GetXamlRoot { get; set; }

        /// <summary>
        /// Shows what settings.json holds. Called again each time the window is activated or the rule
        /// dialog closes: if the file was changed outside the app it reloads when there are no unsaved
        /// edits, otherwise it keeps those edits and raises <see cref="IsExternalChangePending"/>.
        /// </summary>
        public Task LoadAsync() => LoadAsync(forceReload: false);

        private async Task LoadAsync(bool forceReload)
        {
            while (!_activeLoad.IsCompleted)
            {
                await _activeLoad;
                if (!forceReload) return;
            }

            if (_isSaving) return;

            await (_activeLoad = LoadCoreAsync(forceReload));
        }

        private async Task LoadCoreAsync(bool forceReload)
        {
            var s = await settings.LoadSettingsAsync();

            IsFileInvalid = s.IsFailedLoadFallback;
            if (IsFileInvalid)
            {
                IsExternalChangePending = false;
                if (_shown is not null) return;
            }
            else if (ReferenceEquals(s, _shown))
            {
                IsExternalChangePending = false;
                // The tray panel and the hotkey switch the mode inside this same instance.
                if (IsEffectiveNow == s.IsGlobalRouting)
                    ShowBaseRules(s);
                return;
            }
            else if (!forceReload && _shown is not null && HasUnsavedEdits)
            {
                IsExternalChangePending = true;
                return;
            }

            _shown = s;
            _loaded = s.Clone();
            IsExternalChangePending = false;

            Rules.Clear();
            if (s.CustomRules is { } rules)
            {
                foreach (var r in rules)
                    Rules.Add(r.Clone());   // deep copy so UI edits don't mutate persisted list
            }

            IsTunQuicBlocked = s.TunQuicBlockEnabled;
            _restoreBuiltInRules = false;
            DomainStrategy = ReadDomainStrategy(s);
            ShowBaseRules(s);
        }

        private string? ReadDomainStrategy(AppSettings s)
        {
            if (_restoreBuiltInRules || s.AdvancedRouting is not { } advanced)
                return RoutingDomainStrategy.Normalize(s.RoutingDomainStrategy);

            try
            {
                return RoutingDomainStrategy.Normalize(advanced["domainStrategy"]?.ToString());
            }
            catch (ArgumentException)
            {
                // A repeated key, see RoutingRuleRow.FromRouting.
                return null;
            }
        }

        private void ShowBaseRules(AppSettings s)
        {
            IsEffectiveNow = !s.IsGlobalRouting;
            var advanced = s.IsGlobalRouting || _restoreBuiltInRules ? null : s.AdvancedRouting;

            if (s.IsGlobalRouting)
            {
                BaseRulesTitle = L.CustomRules_GlobalTitle;
                BaseRules = RoutingRuleRow.ForGlobalMode();
            }
            else if (advanced is not null)
            {
                BaseRulesTitle = L.CustomRules_AdvancedTitle;
                BaseRules = RoutingRuleRow.FromRouting(advanced);
            }
            else
            {
                BaseRulesTitle = Loc.Format("CustomRules_BuiltInTitle", s.RoutingRegion switch
                {
                    "ru" => L.Personalize_Region_RU,
                    "ir" => L.Personalize_Region_IR,
                    _    => L.Personalize_Region_CN,
                });
                BaseRules = RoutingRuleRow.FromRouting(XrayConfigBuilder.BuildDefaultRoutingTemplate(s));
            }

            RestoreVisibility = advanced is null ? Visibility.Collapsed : Visibility.Visible;
        }

        // ── Commands ──────────────────────────────────────────────────────────

        // Concurrent only so that the button stays enabled, and keeps the focus, behind the dialog.
        [RelayCommand(AllowConcurrentExecutions = true)]
        private Task AddRule() => EditInDialogAsync(null);

        [RelayCommand]
        private Task EditRule(CustomRoutingRule rule) => EditInDialogAsync(rule);

        private async Task EditInDialogAsync(CustomRoutingRule? original)
        {
            if (ShowRuleDialogAsync is not { } showDialog) return;

            CustomRoutingRule? edited;
            _isRuleDialogOpen = true;
            try
            {
                edited = await showDialog(original);
            }
            finally
            {
                _isRuleDialogOpen = false;
            }

            if (edited is not null)
            {
                var index = original is null ? -1 : Rules.IndexOf(original);
                if (index >= 0) Rules[index] = edited;
                else Rules.Add(edited);
            }

            // For a change to the file that the open dialog held back.
            await LoadAsync();
        }

        [RelayCommand]
        private void DeleteRule(CustomRoutingRule rule) => Rules.Remove(rule);

        /// <summary>
        /// Goes back from AdvancedRouting to the region's built-in rules. Only <see cref="Save"/>
        /// writes it, as with every other edit here.
        /// </summary>
        [RelayCommand]
        private async Task RestoreBuiltInRules()
        {
            if (!await dialogs.ShowConfirmationAsync(
                    L.CustomRules_RestoreTitle,
                    L.CustomRules_RestoreMsg,
                    L.CustomRules_RestoreConfirmBtn,
                    xamlRoot: GetXamlRoot?.Invoke()))
                return;

            var s = await settings.LoadSettingsAsync();
            _restoreBuiltInRules = true;
            // The built-in rules' own domainStrategy shows now. It counts as loaded, not as an edit.
            _loaded.RoutingDomainStrategy = s.RoutingDomainStrategy;
            DomainStrategy = ReadDomainStrategy(s);
            ShowBaseRules(s);
        }

        [RelayCommand]
        private Task ReloadFromDisk() => LoadAsync(forceReload: true);

        [RelayCommand]
        private async Task Save()
        {
            while (!_activeLoad.IsCompleted)
                await _activeLoad;

            _isSaving = true;
            try
            {
                await SaveCoreAsync();
            }
            finally
            {
                _isSaving = false;
            }
        }

        private async Task SaveCoreAsync()
        {
            // Loaded again, so that only the edits made here are overwritten: the user may have changed
            // the rest of settings.json meanwhile.
            var s = await settings.LoadSettingsAsync();

            try
            {
                if (!await SaveEditAsync(s, ApplyEdits))
                {
                    // settings.json did not parse. Stop before reapplying, which would run rules the
                    // disk doesn't have, and keep the window open so the edits survive until the file
                    // is repaired.
                    IsFileInvalid = s.IsFailedLoadFallback;
                    if (IsFileInvalid) IsExternalChangePending = false;
                    await dialogs.ShowErrorAsync(
                        L.Settings_InvalidTitle,
                        L.Settings_InvalidMsg,
                        GetXamlRoot?.Invoke());
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CustomRules] Failed to persist: {ex.Message}");
                await dialogs.ShowErrorAsync(
                    L.CustomRules_SaveFailedTitle,
                    ex.Message,
                    GetXamlRoot?.Invoke());
                return;
            }

            // Of the edits made here, only the QUIC block reaches global mode.
            if (reapplyRouting != null && xray.IsRunning && (!s.IsGlobalRouting || IsTunQuicEdited))
            {
                try
                {
                    await reapplyRouting();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CustomRules] Failed to reapply routing: {ex.Message}");
                }
            }

            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        private void ApplyEdits(AppSettings s)
        {
            if (AreRulesEdited)
            {
                s.CustomRules = Rules.Count == 0
                    ? null
                    : Rules.Select(r => r.Clone()).ToList();
            }

            if (_restoreBuiltInRules)
            {
                s.AdvancedRouting = null;
                // Or the next launch would refill it from a backup in the Import folder.
                s.SkipInitialImport = true;
            }

            // Only if changed here: hand-written JSON may leave the key out or spell it differently.
            if (IsDomainStrategyEdited
                && DomainStrategy is { } strategy
                && ReadDomainStrategy(s) is { } saved
                && strategy != saved)
            {
                if (s.AdvancedRouting is { } advanced)
                    advanced["domainStrategy"] = strategy;
                else
                    s.RoutingDomainStrategy = strategy;
            }

            if (IsTunQuicEdited)
                s.TunQuicBlockEnabled = IsTunQuicBlocked;
        }

        /// <summary>
        /// Edits the settings everyone shares and saves them. If the write fails, the edit is taken back:
        /// left in, the next save from anywhere would write it, even after the user undid it here or
        /// cancelled.
        /// </summary>
        private async Task<bool> SaveEditAsync(AppSettings s, Action<AppSettings> edit)
        {
            var before = s.Clone();
            edit(s);

            try
            {
                return await settings.SaveSettingsAsync(s);
            }
            catch
            {
                // Every field this window edits.
                s.CustomRules = before.CustomRules;
                s.AdvancedRouting = before.AdvancedRouting;
                s.SkipInitialImport = before.SkipInitialImport;
                s.RoutingDomainStrategy = before.RoutingDomainStrategy;
                s.TunQuicBlockEnabled = before.TunQuicBlockEnabled;
                throw;
            }
        }

        [RelayCommand]
        private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);

        /// <summary>
        /// Opens settings.json for free editing of the full xray routing object, seeding
        /// AdvancedRouting with the default template on first use.
        /// </summary>
        [RelayCommand]
        private async Task OpenAdvancedEditor()
        {
            var xamlRoot = GetXamlRoot?.Invoke();

            try
            {
                var s = await settings.LoadSettingsAsync();
                if (s.AdvancedRouting is null
                    && await SaveEditAsync(s, edited =>
                        edited.AdvancedRouting = XrayConfigBuilder.BuildDefaultRoutingTemplate(edited)))
                {
                    ShowBaseRules(s);
                }
            }
            catch (Exception ex)
            {
                await dialogs.ShowErrorAsync(
                    L.CustomRules_PrepFailedTitle,
                    ex.Message,
                    xamlRoot);
                return;
            }

            try
            {
                settings.OpenInExternalEditor();
            }
            catch (Exception ex)
            {
                await dialogs.ShowErrorAsync(
                    L.CustomRules_OpenEditorFailedTitle,
                    Loc.Format("CustomRules_OpenEditorFailedMsg", ex.Message),
                    xamlRoot);
            }
        }
    }
}
