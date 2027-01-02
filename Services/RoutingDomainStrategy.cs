using System;

namespace XrayUI.Services
{
    /// <summary>xray's <c>routing.domainStrategy</c> values, persisted and written out as they are.</summary>
    internal static class RoutingDomainStrategy
    {
        public const string AsIs         = "AsIs";
        public const string IPIfNonMatch = "IPIfNonMatch";
        public const string IPOnDemand   = "IPOnDemand";

        /// <summary>The value as the core reads it: case is ignored, and anything unknown is AsIs.</summary>
        public static string Normalize(string? value) =>
            IPIfNonMatch.Equals(value, StringComparison.OrdinalIgnoreCase) ? IPIfNonMatch
            : IPOnDemand.Equals(value, StringComparison.OrdinalIgnoreCase) ? IPOnDemand
            : AsIs;
    }
}
