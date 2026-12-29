namespace XrayUI.Services
{
    /// <summary>Values of <c>ServerEntry.EchForceQuery</c>, which only share links still carry.</summary>
    internal static class EchSettings
    {
        public const string Half = "half";
        public const string Full = "full";

        /// <summary>"half" or "full", otherwise empty, which is how the model stores "none".</summary>
        public static string NormalizeForceQuery(string? value)
        {
            value = value?.Trim().ToLowerInvariant();
            return value is Half or Full ? value : string.Empty;
        }
    }
}
