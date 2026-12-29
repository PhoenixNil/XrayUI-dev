using System;
using System.Diagnostics;
using Microsoft.Windows.Globalization;

namespace XrayUI.Helpers
{
    /// <summary>
    /// One row of <see cref="LanguageHelper.SupportedLanguages"/>. A language carries a fixed
    /// endonym ("简体中文", "English"), so users recognise their own whatever the UI locale. The
    /// "follow system" row (<c>Tag = null</c>) is an action rather than a language, so it takes a
    /// <c>resourceKey</c> and is localized. Not nested, so XAML's <c>x:DataType</c> can reference it.
    /// </summary>
    public sealed partial class LanguageInfo(string? tag, string displayName, string? resourceKey = null)
    {
        public string? Tag { get; } = tag;
        public string DisplayName => resourceKey is null ? displayName : Loc.GetString(resourceKey);
    }

    /// <summary>
    /// Drives <see cref="ApplicationLanguages.PrimaryLanguageOverride"/>. Adding a language is one
    /// row in <see cref="SupportedLanguages"/>: the dropdown, the persisted setting and the index
    /// lookups all read it. Index 0 is "follow system"; null and unknown tags map to it.
    /// </summary>
    public static class LanguageHelper
    {
        public static readonly LanguageInfo[] SupportedLanguages =
        [
            new(null,    "跟随系统", resourceKey: "Language_FollowSystem"),
            new("zh-CN", "简体中文"),
            new("en-US", "English"),
        ];

        /// <summary>The canonical tag, or null for "follow system".</summary>
        public static string? Normalize(string? tag) => TagAt(IndexOf(tag));

        public static int IndexOf(string? tag)
        {
            if (string.IsNullOrEmpty(tag)) return 0;
            for (int i = 0; i < SupportedLanguages.Length; i++)
            {
                if (string.Equals(SupportedLanguages[i].Tag, tag, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return 0;
        }

        public static string? TagAt(int index)
            => (uint)index < (uint)SupportedLanguages.Length
                ? SupportedLanguages[index].Tag
                : null;

        /// <summary>
        /// "Follow system" is applied too, as an empty override, to clear one persisted earlier. Must
        /// run before any XAML resource resolution.
        /// </summary>
        public static void ApplyOverride(string? tag)
        {
            var language = Normalize(tag);

            try
            {
                ApplicationLanguages.PrimaryLanguageOverride = language ?? string.Empty;
            }
            catch (Exception ex)
            {
                var label = string.IsNullOrEmpty(language) ? "follow system" : language;
                Debug.WriteLine($"[Language] Failed to apply '{label}': {ex.Message}");
            }
        }
    }
}
