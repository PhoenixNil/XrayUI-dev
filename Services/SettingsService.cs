using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Services
{
    public class SettingsService
    {
        private static readonly string DataDir = AppPaths.LocalAppDataDir;

        private static readonly string SettingsFile = AppPaths.SettingsJsonPath;
        private static readonly string ServersFile  = Path.Combine(DataDir, "servers.json");

        private AppSettings? _cachedSettings;

        // settings.json's write time as of the read or save behind _cachedSettings.
        private DateTime _cachedWriteTime;

        // Every write to settings.json / servers.json passes this gate, so a factory reset can
        // wait out a write already in flight before it seals the files. Reads of settings.json pass
        // it too, see LoadSettingsAsync.
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        // Set by ResetToDefaultsAsync and left set when it succeeds, because the caller restarts
        // straight afterwards. Any other write before exit would come from state loaded before
        // the reset (a held AppSettings instance, the live server list) and bring the wiped data
        // back. Only touched under _writeGate.
        private bool _writesSealed;

        public SettingsService()
        {
            Directory.CreateDirectory(DataDir);
        }

        /// <summary>False until the app first saves anything. Stays true through a factory reset,
        /// which rewrites both files instead of deleting them.</summary>
        public static bool HasSavedData => File.Exists(SettingsFile) || File.Exists(ServersFile);

        /// <summary>Throws if the OS has no association for .json.</summary>
        public void OpenInExternalEditor()
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = SettingsFile,
                UseShellExecute = true,
            })?.Dispose();
        }

        /// <summary>
        /// Resets all application settings and server entries to defaults on disk,
        /// and deletes user-authored config profiles, generated xray configs, the recent
        /// connections list and the lifecycle log.
        /// On success every later save is refused for the life of the process, so the
        /// caller must restart straight afterwards.
        /// </summary>
        public async Task ResetToDefaultsAsync()
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _writesSealed = true;

                // A failed deletion must reach the caller so it reports failure instead of
                // restarting into an apparently successful but incomplete factory reset.
                if (Directory.Exists(AppPaths.ProfilesDir))
                {
                    Directory.Delete(AppPaths.ProfilesDir, recursive: true);
                }
                File.Delete(AppPaths.XrayConfigPath);
                File.Delete(AppPaths.XrayConfigPreviewPath);
                File.Delete(AppPaths.XraySpeedtestConfigPath);
                // The taskbar's recent list itself is emptied by the startup refresh after the
                // restart, which prunes every ID the (now empty) server list no longer has.
                File.Delete(AppPaths.RecentConnectionsPath);
                // Jump-list launches put the node ID in the lifecycle log's START lines, i.e. the
                // same timestamped history as the recent list. The restart that follows writes
                // this process's EXIT into a fresh file.
                File.Delete(AppPaths.LifecycleLogPath);
                File.Delete(AppPaths.LifecycleLogOldPath);

                var defaultSettings = new AppSettings
                {
                    RoutingRegion = InferDefaultRoutingRegion(),
                };
                _cachedSettings = defaultSettings;
                var settingsJson = JsonSerializer.Serialize(defaultSettings, AppJsonSerializerContext.Readable<AppSettings>());
                var serversJson = JsonSerializer.Serialize([], AppJsonSerializerContext.Readable<List<ServerEntry>>());
                await AtomicFile.WriteAllTextAsync(SettingsFile, settingsJson).ConfigureAwait(false);
                _cachedWriteTime = File.GetLastWriteTimeUtc(SettingsFile);
                await AtomicFile.WriteAllTextAsync(ServersFile, serversJson).ConfigureAwait(false);
            }
            catch
            {
                // No restart follows a failed reset, so the app has to be able to save again.
                _writesSealed = false;
                throw;
            }
            finally
            {
                _writeGate.Release();
            }
        }

        // ── AppSettings ───────────────────────────────────────────────────────

        /// <summary>
        /// Callers share one cached instance, so edits from parallel flows add up. Once something else
        /// writes the file, the next call reads it again and returns a new instance: a hand-edit takes
        /// effect without a restart, and the next save keeps it. Only one made between a caller's load
        /// and its save is still overwritten.
        /// </summary>
        public async Task<AppSettings> LoadSettingsAsync()
        {
            if (_cachedSettings is { } cached && !IsChangedOutside())
                return cached;

            // Behind the gate, where a save of our own in flight can't pass for an outside change.
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_cachedSettings is { } current && !IsChangedOutside())
                    return current;

                if (!File.Exists(SettingsFile))
                    return _cachedSettings ??= new AppSettings { RoutingRegion = InferDefaultRoutingRegion() };

                // Taken first, so that a change during the read is caught by the next call.
                var writeTime = File.GetLastWriteTimeUtc(SettingsFile);
                var json = await File.ReadAllTextAsync(SettingsFile).ConfigureAwait(false);
                // A literal "null" body deserializes to null without throwing. Treat it as a
                // failed load rather than an empty one, or the next save writes defaults over it.
                var loaded = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings)
                             ?? throw new JsonException("settings.json deserialized to null.");

                // Files from before XrayLogLevel existed only have the legacy VerboseXrayLog bool.
                loaded.XrayLogLevel ??= loaded.VerboseXrayLog ? XrayLogLevel.Info : XrayLogLevel.Warning;

                _cachedSettings = loaded;
                _cachedWriteTime = writeTime;
                return loaded;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Failed to load settings: {ex.Message}");
                // Not cached, so a repaired file takes effect without a restart. The mark makes
                // SaveSettingsAsync refuse this instance however late it is saved.
                var fallback = _cachedSettings?.Clone() ?? new AppSettings();
                fallback.IsFailedLoadFallback = true;
                return fallback;
            }
            finally
            {
                _writeGate.Release();
            }
        }

        // A missing file doesn't count: an editor may be replacing it right now.
        private bool IsChangedOutside()
        {
            var file = new FileInfo(SettingsFile);
            return file.Exists && file.LastWriteTimeUtc != _cachedWriteTime;
        }

        /// <summary>
        /// First-run default for <see cref="AppSettings.RoutingRegion"/>. Only an explicit RU or IR
        /// home region deviates from "cn": geosite ships domestic lists for those three only, and the
        /// region is a weak signal otherwise (many zh users run en-US Windows or a US-region VPS).
        /// </summary>
        private static string InferDefaultRoutingRegion()
        {
            try
            {
                var region = Windows.System.UserProfile.GlobalizationPreferences.HomeGeographicRegion;
                if (string.Equals(region, "RU", StringComparison.OrdinalIgnoreCase)) return "ru";
                if (string.Equals(region, "IR", StringComparison.OrdinalIgnoreCase)) return "ir";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Region inference failed: {ex.Message}");
            }
            return "cn";
        }

        /// <summary>
        /// Returns false, without writing, for an instance from a failed load
        /// (<see cref="AppSettings.IsFailedLoadFallback"/>) or after a factory reset
        /// (<see cref="ResetToDefaultsAsync"/>). Callers that report success, or act on it, must
        /// check. Throws on I/O failure.
        /// </summary>
        public async Task<bool> SaveSettingsAsync(AppSettings settings)
        {
            if (settings.IsFailedLoadFallback)
            {
                Debug.WriteLine("[SettingsService] Save refused: settings came from a failed load.");
                return false;
            }

            // Serialized before the gate, so on the caller's thread: the UI thread keeps mutating
            // this instance.
            var json = JsonSerializer.Serialize(settings, AppJsonSerializerContext.Readable<AppSettings>());
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_writesSealed)
                {
                    Debug.WriteLine("[SettingsService] Save refused: a factory reset replaced the files.");
                    return false;
                }

                _cachedSettings = settings;
                await AtomicFile.WriteAllTextAsync(SettingsFile, json).ConfigureAwait(false);
                _cachedWriteTime = File.GetLastWriteTimeUtc(SettingsFile);
                return true;
            }
            finally
            {
                _writeGate.Release();
            }
        }

        // ── Server list ───────────────────────────────────────────────────────

        public async Task<List<ServerEntry>> LoadServersAsync()
        {
            try
            {
                if (!File.Exists(ServersFile))
                    return [];

                var json = await File.ReadAllTextAsync(ServersFile).ConfigureAwait(false);
                var list = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.ListServerEntry)
                           ?? [];

                // Persist once if legacy JSON has no Id keys, so field-initializer-generated
                // Ids don't regenerate on every launch and break LastAutoConnectServerId.
                if (list.Count > 0 && !json.Contains("\"Id\":", StringComparison.Ordinal))
                    await SaveServersAsync(list).ConfigureAwait(false);

                return list;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingsService] Failed to load servers: {ex.Message}");
                return [];
            }
        }

        public async Task SaveServersAsync(IEnumerable<ServerEntry> servers)
        {
            var serverList = servers as List<ServerEntry> ?? servers.ToList();
            var json = JsonSerializer.Serialize(serverList, AppJsonSerializerContext.Readable<List<ServerEntry>>());
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_writesSealed)
                {
                    Debug.WriteLine("[SettingsService] Server save refused: a factory reset replaced the files.");
                    return;
                }

                await AtomicFile.WriteAllTextAsync(ServersFile, json).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
    }
}
