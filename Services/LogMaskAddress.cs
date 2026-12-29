namespace XrayUI.Services
{
    /// <summary>Values of Xray's <c>log.maskAddress</c>, which masks IPs in its log.</summary>
    internal static class LogMaskAddress
    {
        public const string Off = "";
        public const string Quarter = "quarter";
        public const string Half = "half";
        public const string Full = "full";

        public static bool IsEnabled(string? value) =>
            value is Quarter or Half or Full;

        public static string Normalize(string? value) =>
            value is Quarter or Half or Full ? value : Off;
    }
}
