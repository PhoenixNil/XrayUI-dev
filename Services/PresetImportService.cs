using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XrayUI.Models;

namespace XrayUI.Services
{
    public sealed class PresetImportService(SettingsService settings)
    {
        public static bool PresetExists() =>
            File.Exists(PresetPaths.ServersFile)
            || File.Exists(PresetPaths.SettingsFile)
            || ConfigProfileStore.HasProfilesIn(PresetPaths.ProfilesDir);

        public async Task<PresetImportResult> ApplyAsync()
        {
            var importedServers = await TryReplaceServersAsync().ConfigureAwait(false);
            var (subscriptions, rules, advancedRouting) = await TryReplaceSettingsAsync().ConfigureAwait(false);

            // Replaces the files but not the enable switches, which are the recipient's own state. A
            // slot already switched on therefore runs the restored config on the next connect, which
            // is why the result reports the count.
            var importedProfiles = await ConfigProfileStore
                .CopyFromAsync(PresetPaths.ProfilesDir, overwrite: true)
                .ConfigureAwait(false);

            return new(importedServers, subscriptions, rules, advancedRouting, importedProfiles);
        }

        private async Task<int> TryReplaceServersAsync()
        {
            if (!File.Exists(PresetPaths.ServersFile))
                return 0;

            var preset = await PresetReader.ReadRequiredJsonAsync(
                PresetPaths.ServersFile,
                AppJsonSerializerContext.Default.ListServerEntry,
                "PresetImport").ConfigureAwait(false);

            await settings.SaveServersAsync(preset).ConfigureAwait(false);
            return preset.Count;
        }

        // Replace semantics: a missing field in the preset clears the existing value
        // (in contrast to InitialImportService's merge-if-empty behavior).
        private async Task<(int Subscriptions, int CustomRules, bool AdvancedRouting)> TryReplaceSettingsAsync()
        {
            if (!File.Exists(PresetPaths.SettingsFile))
                return (0, 0, false);

            var preset = await PresetReader.ReadRequiredJsonAsync(
                PresetPaths.SettingsFile,
                AppJsonSerializerContext.Default.PresetSettings,
                "PresetImport").ConfigureAwait(false);

            var target = await settings.LoadSettingsAsync().ConfigureAwait(false);

            if (target.IsFailedLoadFallback)
            {
                // A restore is how to rescue an unreadable settings.json, so it builds on clean
                // defaults: SaveSettingsAsync would refuse the instance a failed load hands back.
                target = new AppSettings();
            }

            target.Subscriptions = preset.Subscriptions is { Count: > 0 } subscriptions
                ? subscriptions.ConvertAll(static sub => sub.ToSubscription())
                : null;
            target.CustomRules = preset.CustomRules is { Count: > 0 } rules ? [.. rules] : null;
            target.AdvancedRouting = preset.AdvancedRouting?.DeepClone() as JsonObject;

            await settings.SaveSettingsAsync(target).ConfigureAwait(false);

            return (
                target.Subscriptions?.Count ?? 0,
                target.CustomRules?.Count ?? 0,
                target.AdvancedRouting is not null);
        }
    }

    public sealed record PresetImportResult(
        int ImportedServers,
        int ImportedSubscriptions,
        int ImportedCustomRules,
        bool ImportedAdvancedRouting,
        int ImportedProfiles);
}
