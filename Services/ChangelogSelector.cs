using System;
using System.Collections.Generic;
using System.Linq;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>Resolves one release's feed entry to one language.</summary>
    internal static class ChangelogSelector
    {
        /// <param name="target">
        /// The version being offered. The feed carries a release's notes before its tag is pushed
        /// (release.yml's changelog-gate requires that order), so its newest entry is often not the
        /// one being installed. No match returns empty, and the dialog drops the notes section.
        /// </param>
        /// <param name="language">"zh" or "en". Falls back to the other when it has no lines.</param>
        public static List<string> SelectForVersion(
            ChangelogFeed? feed, Version target, string? language)
        {
            if (feed?.Versions is null) return [];

            var preferZh = language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;

            foreach (var entry in feed.Versions)
            {
                if (entry is null) continue;
                if (!Version.TryParse(entry.Version, out var parsed)) continue;
                if (AppVersion.CompareNormalized(parsed, target) != 0) continue;

                var preferred = Clean(preferZh ? entry.Zh : entry.En);
                return preferred.Count > 0
                    ? preferred
                    : Clean(preferZh ? entry.En : entry.Zh);
            }

            return [];
        }

        private static List<string> Clean(List<string>? lines) =>
            lines?.Where(static line => !string.IsNullOrWhiteSpace(line))
                .Select(static line => line.Trim()).ToList() ?? [];
    }
}
