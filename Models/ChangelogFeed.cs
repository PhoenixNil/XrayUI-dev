using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace XrayUI.Models
{
    /// <summary>
    /// Shape of <c>https://www.xrayui.site/changelog.json</c>: user-facing release notes, kept on the
    /// website so the GitHub release page can stay a plain technical PR list. One entry per version,
    /// in no particular order, with both languages side by side.
    /// </summary>
    internal sealed class ChangelogFeed
    {
        [JsonPropertyName("versions")] public List<ChangelogVersion>? Versions { get; set; }
    }

    internal sealed class ChangelogVersion
    {
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("zh")]      public List<string>? Zh { get; set; }
        [JsonPropertyName("en")]      public List<string>? En { get; set; }
    }
}
