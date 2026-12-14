using System;
using System.Collections.Generic;
using System.Linq;

namespace XrayUI.Services
{
    public static class CustomRuleValueParser
    {
        public static List<string> Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return [];

            // Commas and semicolons are valid inside regexes and paths. Only line breaks
            // separate values. Keep the first spelling for case-insensitive duplicates.
            return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
