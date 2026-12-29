using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>
    /// Reads and writes the two hand-written config profiles, fixed files under
    /// <c>%LocalAppData%\XrayUI\profiles\</c> that users can also drop in themselves. Does no
    /// validation: the editor runs <see cref="ConfigProfileJson.Validate"/> before writing, and
    /// XrayConfigBuilder again on the way in, which catches a file edited outside the app.
    /// </summary>
    public sealed class ConfigProfileStore
    {
        private static readonly string[] LiveProfilePaths =
            [AppPaths.ProxyProfilePath, AppPaths.TunProfilePath];

        /// <summary>The same profile's path inside a preset folder.</summary>
        private static string InDir(string dir, string livePath) =>
            Path.Combine(dir, Path.GetFileName(livePath));

        public static string PathFor(bool tunSlot) =>
            tunSlot ? AppPaths.TunProfilePath : AppPaths.ProxyProfilePath;

        /// <summary>The raw profile text, or null when the slot has no file yet.</summary>
        public async Task<string?> ReadAsync(bool tunSlot)
        {
            var path = PathFor(tunSlot);
            if (!File.Exists(path)) return null;

            return await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }

        public async Task WriteAsync(bool tunSlot, string json)
        {
            Directory.CreateDirectory(AppPaths.ProfilesDir);
            await AtomicFile.WriteAllTextAsync(PathFor(tunSlot), json).ConfigureAwait(false);
        }

        /// <summary>
        /// The profile for the next start, or null to use the generated config. TUN mode picks the
        /// slot, not what the files contain, so a start elevated for TUN can't run the system-proxy
        /// profile.
        /// </summary>
        public async Task<string?> LoadActiveAsync(AppSettings settings, bool tunMode)
        {
            var enabled = tunMode ? settings.UseTunConfigProfile : settings.UseProxyConfigProfile;
            if (!enabled) return null;

            // Deliberately not ReadAsync: a missing file here means the user enabled a profile
            // and then deleted it out of the folder. Falling back to the generated config would
            // start something they did not ask for while the UI still says "custom".
            var path = PathFor(tunMode);
            if (!File.Exists(path))
                throw new FileNotFoundException(Loc.Format("Error_ConfigProfileMissingMsg", path), path);

            return await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }

        /// <summary>
        /// Mirrors the saved profiles into <paramref name="destDir"/>, deleting the copy of any slot
        /// the user no longer has, so an export describes the current state. Returns how many it holds.
        /// </summary>
        public static async Task<int> CopyToAsync(string destDir)
        {
            var copied = 0;

            foreach (var source in LiveProfilePaths)
            {
                var target = InDir(destDir, source);

                if (File.Exists(source))
                {
                    await CopyAsync(source, target).ConfigureAwait(false);
                    copied++;
                }
                else if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }

            return copied;
        }

        /// <summary>
        /// Copies profiles out of a preset folder into the live one. Never deletes: the enable switches
        /// don't travel with a preset, and a slot switched on with no file behind it is the one state
        /// <see cref="LoadActiveAsync"/> refuses to start.
        /// </summary>
        /// <param name="overwrite">False fills only the slots with no file yet (first-launch
        /// import); true replaces them (explicit restore).</param>
        public static async Task<int> CopyFromAsync(string sourceDir, bool overwrite)
        {
            if (!Directory.Exists(sourceDir)) return 0;

            var copied = 0;

            foreach (var target in LiveProfilePaths)
            {
                var source = InDir(sourceDir, target);

                if (!File.Exists(source)) continue;
                if (!overwrite && File.Exists(target)) continue;

                await CopyAsync(source, target).ConfigureAwait(false);
                copied++;
            }

            return copied;
        }

        public static bool HasProfilesIn(string sourceDir) =>
            Directory.Exists(sourceDir)
            && LiveProfilePaths.Any(live => File.Exists(InDir(sourceDir, live)));

        private static async Task CopyAsync(string source, string target)
        {
            var text = await File.ReadAllTextAsync(source).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await AtomicFile.WriteAllTextAsync(target, text).ConfigureAwait(false);
        }

        public static void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.ProfilesDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppPaths.ProfilesDir,
                    UseShellExecute = true,
                })?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigProfileStore] OpenFolder failed: {ex.Message}");
            }
        }
    }
}
