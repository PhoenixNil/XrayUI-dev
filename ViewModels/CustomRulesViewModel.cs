using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    public partial class CustomRulesViewModel(
        SettingsService settings,
        XrayService xray,
        IDialogService dialogs,
        Func<Task>? reapplyRouting) : ObservableObject
    {
        public ObservableCollection<CustomRoutingRule> Rules { get; } = [];

        /// <summary>True, iff current RoutingMode is "smart". UI shows a banner when false.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsNotEffectiveNow))]
        [NotifyPropertyChangedFor(nameof(NotEffectiveVisibility))]
        public partial bool IsEffectiveNow { get; private set; }

        public bool IsNotEffectiveNow => !IsEffectiveNow;

        // Direct Visibility binding — avoids converter lookup in Window root.
        public Visibility NotEffectiveVisibility => IsEffectiveNow ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// The view opens AddRuleDialog: blank for null, otherwise editing the given rule. On confirm it
        /// calls <see cref="AddNewRule"/> or <see cref="ReplaceRule"/>.
        /// </summary>
        public event EventHandler<CustomRoutingRule?>? ShowAddOrEditDialogRequested;

        public event EventHandler? CloseRequested;

        /// <summary>Raised after settings.json is opened in an external editor.</summary>
        public event EventHandler? AdvancedEditorOpened;

        /// <summary>The hosting window's root, so error dialogs open on that window.</summary>
        public Func<XamlRoot?>? GetXamlRoot { get; set; }

        public async Task LoadAsync()
        {
            var s = await settings.LoadSettingsAsync();

            Rules.Clear();
            if (s.CustomRules is { } rules)
            {
                foreach (var r in rules)
                    Rules.Add(r.Clone());   // deep copy so UI edits don't mutate persisted list
            }

            IsEffectiveNow = s.RoutingMode == "smart";
        }

        /// <summary>
        /// For when settings.json was edited outside the app: the changes show up, and the next Save
        /// doesn't overwrite them.
        /// </summary>
        public async Task ReloadFromDiskAsync()
        {
            settings.InvalidateCache();
            await LoadAsync();
        }

        // ── Called by View after dialog returns ───────────────────────────────
        public void AddNewRule(CustomRoutingRule rule) => Rules.Add(rule);

        public void ReplaceRule(CustomRoutingRule original, CustomRoutingRule updated)
        {
            var idx = Rules.IndexOf(original);
            if (idx >= 0) Rules[idx] = updated;
        }

        // ── Commands ──────────────────────────────────────────────────────────

        [RelayCommand]
        private void AddRule() => ShowAddOrEditDialogRequested?.Invoke(this, null);

        [RelayCommand]
        private void EditRule(CustomRoutingRule rule) =>
            ShowAddOrEditDialogRequested?.Invoke(this, rule);

        [RelayCommand]
        private void DeleteRule(CustomRoutingRule rule) => Rules.Remove(rule);

        [RelayCommand]
        private async Task Save()
        {
            // Reloaded, so that only CustomRules is overwritten: the user may have edited the rest of
            // settings.json through the advanced editor meanwhile.
            var s = await settings.ReloadAsync();
            s.CustomRules = Rules.Count == 0
                ? null
                : Rules.Select(r => r.Clone()).ToList();

            try
            {
                if (!await settings.SaveSettingsAsync(s))
                {
                    // settings.json did not parse, so the reload above fell back to defaults. Stop
                    // before reapplying, which would run rules the disk doesn't have, and keep the
                    // window open so the edits survive until the file is repaired.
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
            }

            if (reapplyRouting != null && xray.IsRunning && s.RoutingMode == "smart")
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
                if (s.AdvancedRouting is null)
                {
                    s.AdvancedRouting = XrayConfigBuilder.BuildDefaultRoutingTemplate(s);
                    await settings.SaveSettingsAsync(s);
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
                AdvancedEditorOpened?.Invoke(this, EventArgs.Empty);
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
