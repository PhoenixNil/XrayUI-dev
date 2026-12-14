using System;
using System.Text.Json;

namespace XrayUI.Services
{
    /// <summary>Reads the visitor's reported location from Gemini's K4WWud response.</summary>
    internal static class GeminiResponse
    {
        public static bool IsAvailable(string body)
        {
            // Skip the anti-XSS prefix before the outer array.
            int start = body.IndexOf("[[", StringComparison.Ordinal);
            if (start < 0) return false;

            // [["wrb.fr", "K4WWud", innerJson, ...]] wraps [[location, ...]] as a string.
            using var outer = JsonDocument.Parse(body.AsMemory(start));
            if (outer.RootElement[0, 2] is not { Length: > 0 } json) return false;

            using var inner = JsonDocument.Parse(json);
            return inner.RootElement[0, 0] is { Length: > 0 } location && !IsBlockedRegion(location);
        }

        // Only the two nested tables in this RPC use this optional string lookup.
        extension(JsonElement rows)
        {
            private string? this[int row, int column]
            {
                get
                {
                    if (rows.ValueKind != JsonValueKind.Array || (uint)row >= rows.GetArrayLength()) return null;
                    var cells = rows[row];
                    if (cells.ValueKind != JsonValueKind.Array || (uint)column >= cells.GetArrayLength()) return null;
                    var cell = cells[column];
                    return cell.ValueKind == JsonValueKind.String ? cell.GetString() : null;
                }
            }
        }

        // Mainland China is blocked, but its SARs and Taiwan are not.
        private static readonly string[] ChinaTerms = ["China", "中国"];
        private static readonly string[] ChinaExceptions = ["Hong Kong", "香港", "Macau", "Macao", "澳门", "Taiwan", "台湾"];

        // Regions where Gemini is unavailable regardless of its own flag.
        private static readonly string[] OtherBlockedTerms =
        [
            "Russia", "俄罗斯",
            "Iran", "伊朗",
            "North Korea", "朝鲜",
            "Syria", "叙利亚",
            "Cuba", "古巴"
        ];

        private static bool IsBlockedRegion(string location)
        {
            bool isChinaMainland = ContainsAny(location, ChinaTerms) && !ContainsAny(location, ChinaExceptions);
            return isChinaMainland || ContainsAny(location, OtherBlockedTerms);
        }

        private static bool ContainsAny(string text, ReadOnlySpan<string> terms)
        {
            foreach (var term in terms)
            {
                if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
