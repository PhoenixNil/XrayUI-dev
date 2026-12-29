namespace XrayUI.Services
{
    /// <summary>The XHTTP transport modes.</summary>
    internal static class XhttpSettings
    {
        public const string Auto = "auto";
        public const string PacketUp = "packet-up";
        public const string StreamUp = "stream-up";
        public const string StreamOne = "stream-one";

        /// <summary>Canonical mode values, in the order the edit dialog offers them.</summary>
        public static readonly string[] Modes = [Auto, PacketUp, StreamUp, StreamOne];

        /// <summary>
        /// The canonical mode, or empty for "not set" (xray then uses auto) and for anything unknown: a
        /// typo, or a grpc link's "mode" (gun/multi), must never produce a config that fails to load.
        /// </summary>
        public static string NormalizeMode(string? value)
        {
            value = value?.Trim().ToLowerInvariant();
            return value is Auto or PacketUp or StreamUp or StreamOne ? value : string.Empty;
        }
    }
}
