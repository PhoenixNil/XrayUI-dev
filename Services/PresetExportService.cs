using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using XrayUI.Models;

namespace XrayUI.Services
{
    public class PresetExportService(SettingsService settings)
    {
        public async Task<string> ExportAsync()
        {
            Directory.CreateDirectory(PresetPaths.Dir);

            var servers = await settings.LoadServersAsync().ConfigureAwait(false);
            var current = await settings.LoadSettingsAsync().ConfigureAwait(false);

            var preset = new PresetSettings
            {
                Subscriptions = current.Subscriptions is { Count: > 0 } subscriptions
                    ? subscriptions.ConvertAll(SubscriptionPresetEntry.FromSubscription)
                    : null,
                CustomRules = current.CustomRules is { Count: > 0 } rules ? [.. rules] : null,
                AdvancedRouting = current.AdvancedRouting?.DeepClone() as JsonObject,
            };

            var serversJson = JsonSerializer.Serialize(
                servers,
                AppJsonSerializerContext.Readable<List<ServerEntry>>());
            await File.WriteAllTextAsync(PresetPaths.ServersFile, serversJson).ConfigureAwait(false);

            var settingsJson = JsonSerializer.Serialize(
                preset,
                AppJsonSerializerContext.Readable<PresetSettings>());
            await File.WriteAllTextAsync(PresetPaths.SettingsFile, settingsJson).ConfigureAwait(false);

            // The two enable switches stay behind: a bundle that silently starts the recipient on
            // a config they have never read is a worse default than one they opt into.
            await ConfigProfileStore.CopyToAsync(PresetPaths.ProfilesDir).ConfigureAwait(false);

            return PresetPaths.Dir;
        }
    }
}
