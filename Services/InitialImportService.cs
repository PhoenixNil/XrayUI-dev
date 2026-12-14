using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XrayUI.Models;

namespace XrayUI.Services
{
    public class InitialImportService(SettingsService settings)
    {
        public async Task ImportAsync()
        {
            if (!Directory.Exists(PresetPaths.Dir))
                return;

            try
            {
                if ((await settings.LoadSettingsAsync().ConfigureAwait(false)).SkipInitialImport)
                    return;

                await TryImportServersAsync().ConfigureAwait(false);
                await TryImportSettingsAsync().ConfigureAwait(false);
                await TryImportProfilesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[InitialImport] Import failed: {ex}");
            }
        }

        /// <summary>
        /// Fills only the slots with no profile yet, matching how servers and settings are
        /// treated here. The enable switches are not part of the preset, so the files land
        /// inert and the user turns them on after reading them.
        /// </summary>
        private static async Task TryImportProfilesAsync()
        {
            var copied = await ConfigProfileStore
                .CopyFromAsync(PresetPaths.ProfilesDir, overwrite: false)
                .ConfigureAwait(false);

            if (copied > 0)
                Debug.WriteLine($"[InitialImport] Imported {copied} config profiles.");
        }

        private async Task TryImportServersAsync()
        {
            if (!File.Exists(PresetPaths.ServersFile))
                return;

            var existing = await settings.LoadServersAsync().ConfigureAwait(false);
            if (existing.Count > 0)
                return;

            var preset = await PresetReader.ReadJsonAsync(
                PresetPaths.ServersFile,
                AppJsonSerializerContext.Default.ListServerEntry,
                static () => [],
                "InitialImport").ConfigureAwait(false);
            if (preset.Count == 0)
                return;

            await settings.SaveServersAsync(preset).ConfigureAwait(false);
            Debug.WriteLine($"[InitialImport] Imported {preset.Count} servers.");
        }

        private async Task TryImportSettingsAsync()
        {
            if (!File.Exists(PresetPaths.SettingsFile))
                return;

            var preset = await PresetReader.ReadJsonAsync(
                PresetPaths.SettingsFile,
                AppJsonSerializerContext.Default.PresetSettings,
                static () => new PresetSettings(),
                "InitialImport").ConfigureAwait(false);

            if (preset.Subscriptions is not { Count: > 0 }
                && preset.CustomRules is not { Count: > 0 }
                && preset.AdvancedRouting is null)
                return;

            var target = await settings.LoadSettingsAsync().ConfigureAwait(false);
            var changed = false;

            if (target.Subscriptions is not { Count: > 0 } && preset.Subscriptions is { Count: > 0 } subscriptions)
            {
                target.Subscriptions = subscriptions.ConvertAll(static sub => sub.ToSubscription());
                changed = true;
            }

            if (target.CustomRules is not { Count: > 0 } && preset.CustomRules is { Count: > 0 } rules)
            {
                target.CustomRules = [.. rules];
                changed = true;
            }

            if (target.AdvancedRouting is null && preset.AdvancedRouting is { } routing)
            {
                target.AdvancedRouting = routing.DeepClone() as JsonObject;
                changed = true;
            }

            if (!changed)
                return;

            await settings.SaveSettingsAsync(target).ConfigureAwait(false);
            Debug.WriteLine("[InitialImport] Imported subscriptions/custom rules/advanced routing.");
        }
    }
}
