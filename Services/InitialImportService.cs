using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using XrayUI.Models;

namespace XrayUI.Services
{
    public class InitialImportService(SettingsService settings)
    {
        /// <summary>
        /// Fills a new install from the Import folder. Only before anything is saved: Export writes to
        /// the same folder, so a later import would bring back what the user has deleted since.
        /// </summary>
        public async Task ImportAsync()
        {
            if (SettingsService.HasSavedData || !Directory.Exists(PresetPaths.Dir))
                return;

            try
            {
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
        /// Fills only the slots with no profile yet. The enable switches are not part of the preset,
        /// so the files land inert and the user turns them on after reading them.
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
            target.Subscriptions = preset.Subscriptions?.ConvertAll(static sub => sub.ToSubscription());
            target.CustomRules = preset.CustomRules;
            target.AdvancedRouting = preset.AdvancedRouting;

            await settings.SaveSettingsAsync(target).ConfigureAwait(false);
            Debug.WriteLine("[InitialImport] Imported subscriptions/custom rules/advanced routing.");
        }
    }
}
