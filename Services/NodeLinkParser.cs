using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>
    /// Parses proxy share links (ss://, vmess://, vless://, hysteria2://, trojan://, anytls://,
    /// socks5://) into ServerEntry instances.
    /// Returns null on any parse failure.
    /// </summary>
    public static class NodeLinkParser
    {
        public static ServerEntry? Parse(string rawLink)
        {
            if (string.IsNullOrWhiteSpace(rawLink))
                return null;

            rawLink = rawLink.Trim().TrimStart('\uFEFF').Trim();

            try
            {
                if (rawLink.StartsWith("ss://",        StringComparison.OrdinalIgnoreCase)) return ParseSs(rawLink);
                if (rawLink.StartsWith("vmess://",     StringComparison.OrdinalIgnoreCase)) return ParseVmess(rawLink);
                if (rawLink.StartsWith("vless://",     StringComparison.OrdinalIgnoreCase)) return ParseVless(rawLink);
                if (rawLink.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase)) return ParseHysteria2(rawLink);
                if (rawLink.StartsWith("trojan://",    StringComparison.OrdinalIgnoreCase)) return ParseTrojan(rawLink);
                if (rawLink.StartsWith("anytls://",    StringComparison.OrdinalIgnoreCase)) return ParseAnyTls(rawLink);
                if (rawLink.StartsWith("socks5://",    StringComparison.OrdinalIgnoreCase)) return ParseSocks5(rawLink);

                return null;
            }
            catch
            {
                return null;
            }
        }

        // ── Shadowsocks ───────────────────────────────────────────────────────

        private static ServerEntry? ParseSs(string link)
        {
            var (rest, name) = SplitFragment(link["ss://".Length..]);

            // SS share links may carry a query (e.g. ?type=tcp from cross-protocol generators).
            // We ignore unknown params, but reject SIP003 plugin links — xray-core has no
            // SIP003 outbound, so silently dropping `plugin=...` would save an unconnectable node.
            var queryIdx = rest.IndexOf('?');
            if (queryIdx >= 0)
            {
                var query = new LinkQuery(rest[queryIdx..]);
                if (query["plugin"] is not null)
                    return null;
                rest = rest[..queryIdx];
            }

            string credentials, hostPart;
            var at = rest.LastIndexOf('@');
            if (at > 0)
            {
                // SIP002 permits one trailing slash after the port, but no path.
                hostPart = rest[(at + 1)..];
                var slash = hostPart.IndexOf('/');
                if (slash >= 0)
                {
                    if (slash != hostPart.Length - 1) return null;
                    hostPart = hostPart[..slash];
                }

                // SIP002 normally encodes method:password as Base64. Raw SS2022
                // credentials may instead percent-encode '+', '/' and '='.
                var userInfo = rest[..at];
                var decoded = TryBase64Decode(userInfo);
                credentials = decoded?.Contains(':') == true ? decoded : Uri.UnescapeDataString(userInfo);
            }
            else
            {
                // Legacy links encode the entire method:password@host:port.
                if (TryBase64Decode(rest) is not { } decoded) return null;
                at = decoded.LastIndexOf('@');
                if (at < 0) return null;
                credentials = decoded[..at];
                hostPart = decoded[(at + 1)..];
            }

            var colon = credentials.IndexOf(':');
            if (colon < 0) return null;

            var (host, port) = SplitHostPort(hostPart);
            return new ServerEntry
            {
                Name       = name,
                Protocol   = "ss",
                Encryption = credentials[..colon],
                Password   = credentials[(colon + 1)..],
                Host       = host,
                Port       = port,
                Network    = "tcp"
            };
        }

        // ── VMess ─────────────────────────────────────────────────────────────

        private static ServerEntry? ParseVmess(string link)
        {
            if (TryBase64Decode(link["vmess://".Length..]) is not { } json) return null;

            using var doc  = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string GetStr(string key, string def = "") =>
                root.TryGetProperty(key, out var v) ? v.GetString() ?? def : def;
            int GetInt(string key, int def = 0) =>
                root.TryGetProperty(key, out var v)
                    ? (v.ValueKind == JsonValueKind.Number ? v.GetInt32()
                       : int.TryParse(v.GetString(), out int n) ? n : def)
                    : def;

            var security = GetStr("tls") == "tls" ? "tls" : "none";

            return new ServerEntry
            {
                Name        = GetStr("ps"),
                Protocol    = "vmess",
                Host        = GetStr("add"),
                Port        = GetInt("port"),
                Uuid        = GetStr("id"),
                AlterId     = GetInt("aid"),
                Network     = GetStr("net", "tcp"),
                Path        = GetStr("path"),
                WsHost      = GetStr("host"),
                Security    = security,
                Sni         = GetStr("sni"),
                Fingerprint = GetStr("fp"),
                AllowInsecure = IsTruthy(GetStr("allowInsecure")) || IsTruthy(GetStr("insecure")),
                Finalmask   = FinalmaskJson.NormalizeForStorage(GetStr("fm", GetStr("finalmask"))),
                Encryption  = ServerEntry.GetEncryptionLabel(security)
            };
        }

        // ── VLESS ─────────────────────────────────────────────────────────────

        private static ServerEntry? ParseVless(string link)
        {
            // vless://uuid@host:port?params#name
            var uri = new Uri(link);
            var query = new LinkQuery(uri.Query);
            var network  = query["type"] ?? "tcp";
            var security = query["security"] ?? "none";
            var vlessEncryption = query["encryption"] ?? string.Empty;
            var publicKey = query["pbk"] ?? string.Empty;

            // The core refuses REALITY without a public key, so such a link is unusable.
            if (string.Equals(security, "reality", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(publicKey))
                return null;

            // Gated on xhttp: grpc links reuse the "mode" key for gun/multi. Case-insensitive
            // because network keeps the URI's original casing (only the builder lowercases).
            var isXhttp = string.Equals(network, "xhttp", StringComparison.OrdinalIgnoreCase);

            return new ServerEntry
            {
                Name        = LinkName(uri),
                Protocol    = "vless",
                Host        = uri.Host,
                Port        = uri.Port,
                Uuid        = uri.UserInfo,
                Network     = network,
                Security    = security,
                Sni         = query["sni", "servername"] ?? string.Empty,
                Fingerprint = query["fp"] ?? string.Empty,
                AllowInsecure = query.AllowInsecure,
                EchConfigList = query["echConfigList", "ech"] ?? string.Empty,
                EchForceQuery = EchSettings.NormalizeForceQuery(query["echForceQuery", "echfq"]),
                PublicKey   = publicKey,
                ShortId     = query["sid"] ?? string.Empty,
                SpiderX     = query["spx"] ?? string.Empty,
                Path        = query["path", "serviceName"] ?? string.Empty,
                WsHost      = query["host"] ?? string.Empty,
                XhttpMode   = isXhttp ? XhttpSettings.NormalizeMode(query["mode"]) : string.Empty,
                XhttpExtra  = isXhttp ? FinalmaskJson.NormalizeForStorage(query["extra"]) : string.Empty,
                Flow        = query["flow"] ?? string.Empty,
                VlessEncryption = vlessEncryption == "none" ? string.Empty : vlessEncryption,
                Finalmask   = FinalmaskJson.NormalizeForStorage(query["fm"]),
                Encryption  = ServerEntry.GetEncryptionLabel(security)
            };
        }

        // ── Hysteria2 ─────────────────────────────────────────────────────────

        private static ServerEntry? ParseHysteria2(string link)
        {
            var (normalizedLink, addressPortRange) = SplitHysteria2PortRange(link);

            var uri = new Uri(normalizedLink);
            var query = new LinkQuery(uri.Query);

            return new ServerEntry
            {
                Name       = LinkName(uri),
                Protocol   = "hysteria2",
                Host       = uri.Host,
                Port       = uri.Port,
                Password   = Uri.UnescapeDataString(uri.UserInfo),
                Network    = "udp",
                Security   = "tls",
                Sni        = query["sni"] ?? string.Empty,
                AllowInsecure = query.AllowInsecure,
                PinnedPeerCertSha256 =
                    (query["pinSHA256", "pinnedPeerCertSha256"] ?? string.Empty).Trim(),
                Finalmask  = BuildHysteria2Finalmask(query, addressPortRange),
                Encryption = "TLS"
            };
        }

        /// <summary>
        /// hysteria2's own URI form expresses port hopping as a range or list in the address
        /// ("host:35000-39000", "host:35000,36000"). System.Uri rejects a non-numeric port
        /// outright, so parsing the raw link threw and the node vanished at import. Rewrite the
        /// address down to its first port and hand the range back for the finalmask fold-in.
        /// </summary>
        private static (string link, string? portRange) SplitHysteria2PortRange(string link)
        {
            var schemeEnd = link.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return (link, null);
            schemeEnd += 3;

            var authorityEnd = link.IndexOfAny(['/', '?', '#'], schemeEnd);
            if (authorityEnd < 0) authorityEnd = link.Length;

            // Auth may itself contain ':' and '@', so the host starts after the LAST '@'.
            var authority = link.AsSpan()[schemeEnd..authorityEnd];
            var hostStart = schemeEnd + authority.LastIndexOf('@') + 1;
            var hostPort  = link[hostStart..authorityEnd];

            int colon;
            if (hostPort.StartsWith('['))
            {
                var close = hostPort.IndexOf(']');
                if (close < 0) return (link, null);
                colon = hostPort.IndexOf(':', close);
            }
            else
            {
                colon = hostPort.LastIndexOf(':');
            }
            if (colon < 0) return (link, null);

            var portPart = hostPort[(colon + 1)..];
            var separator = portPart.IndexOfAny(['-', ',']);
            if (separator < 0) return (link, null);

            var firstPort = portPart[..separator];
            if (!int.TryParse(firstPort, out _)) return (link, null);

            // The port runs to the end of the authority by construction, so the tail resumes at
            // authorityEnd — no need to re-derive it from the port length.
            var portStart = hostStart + colon + 1;
            return (string.Concat(link.AsSpan(0, portStart), firstPort, link.AsSpan(authorityEnd)), portPart);
        }

        private static string BuildHysteria2Finalmask(LinkQuery query, string? addressPortRange)
        {
            var finalmask = FinalmaskJson.NormalizeForStorage(query["fm", "finalmask"]);

            var obfs = query["obfs"];
            if (string.Equals(obfs, "salamander", StringComparison.OrdinalIgnoreCase))
            {
                var obfsPassword = query["obfs-password", "obfs_password", "obfsPassword"];
                if (obfsPassword is not null)
                    finalmask = FinalmaskJson.AddHysteria2SalamanderMask(finalmask, obfsPassword);
            }

            // Query param wins over the address form — a client that emits both meant the param.
            var ports = query["mport", "ports"] ?? addressPortRange;
            if (!string.IsNullOrWhiteSpace(ports))
                finalmask = FinalmaskJson.AddHysteria2UdpHop(finalmask, ports);

            return finalmask;
        }

        // Trojan

        private static ServerEntry? ParseTrojan(string link)
        {
            var uri = new Uri(link);
            var password = Uri.UnescapeDataString(uri.UserInfo);
            if (string.IsNullOrEmpty(password)) return null;

            var query = new LinkQuery(uri.Query);
            var network = NormalizeTrojanNetwork(query["type", "network"] ?? "tcp");
            var security = query["security"];
            security = string.IsNullOrWhiteSpace(security) ? "tls" : security.ToLowerInvariant();

            return new ServerEntry
            {
                Name          = LinkName(uri),
                Protocol      = "trojan",
                Host          = uri.Host,
                Port          = uri.Port > 0 ? uri.Port : 443,
                Password      = password,
                Network       = network,
                Security      = security,
                Sni           = query["sni", "servername", "peer"] ?? string.Empty,
                Fingerprint   = query["fp"] ?? string.Empty,
                AllowInsecure = query.AllowInsecure,
                Path          = query["path", "serviceName"] ?? string.Empty,
                WsHost        = query["host"] ?? string.Empty,
                Finalmask     = FinalmaskJson.NormalizeForStorage(query["fm"]),
                Encryption    = ServerEntry.GetEncryptionLabel(security)
            };
        }

        // ── AnyTLS ────────────────────────────────────────────────────────────

        private static ServerEntry? ParseAnyTls(string link)
        {
            // anytls://password@host:port?sni=..&insecure=1#name — the password rides in the
            // userinfo (percent-encoded). anytls is always TCP, but Xray dials it under either
            // TLS or REALITY: the official scheme predates reality and omits it, so generators
            // reuse the VLESS reality keys (security=reality&pbk=&sid=&spx=).
            var uri = new Uri(link);
            var password = Uri.UnescapeDataString(uri.UserInfo);
            if (string.IsNullOrEmpty(password)) return null;

            var query = new LinkQuery(uri.Query);
            // Anything but REALITY is TLS: anytls never runs in plaintext.
            bool isReality = string.Equals(query["security"], "reality", StringComparison.OrdinalIgnoreCase);
            var publicKey = isReality ? query["pbk"] ?? string.Empty : string.Empty;
            // The core refuses REALITY without a public key, so such a link is unusable.
            if (isReality && string.IsNullOrWhiteSpace(publicKey)) return null;

            // fp/pbk/sid/spx/hpkp/fm go past the two-parameter (sni/insecure) anytls scheme; a
            // stock anytls client ignores the extras, but they let reality/SNI-masquerade/
            // finalmask survive a share round-trip.
            return new ServerEntry
            {
                Name          = LinkName(uri),
                Protocol      = "anytls",
                Host          = uri.Host,
                Port          = uri.Port > 0 ? uri.Port : 443,
                Password      = password,
                Network       = "tcp",
                Security      = isReality ? "reality" : "tls",
                Sni           = query["sni", "servername"] ?? string.Empty,
                Fingerprint   = query["fp"] ?? string.Empty,
                AllowInsecure = query.AllowInsecure,
                // REALITY authenticates by public key and has no tlsSettings, so pbk/sid/spx and
                // the cert pin are mutually exclusive by construction.
                PublicKey     = publicKey,
                ShortId       = isReality ? query["sid"] ?? string.Empty : string.Empty,
                SpiderX       = isReality ? query["spx"] ?? string.Empty : string.Empty,
                // hpkp is mihomo's key for the pin (hex SHA-256, the same value); pinSHA256 is
                // hysteria2's spelling, accepted too. Losing it would leave an insecure=1 link
                // with no verification at all, while the core enforces a pin even then.
                PinnedPeerCertSha256 = isReality
                    ? string.Empty
                    : (query["hpkp", "pinSHA256", "pinnedPeerCertSha256"] ?? string.Empty).Trim(),
                Finalmask     = FinalmaskJson.NormalizeForStorage(query["fm"]),
                Encryption    = isReality ? "Reality" : "TLS"
            };
        }

        // ── SOCKS5 ────────────────────────────────────────────────────────────

        // Standard URIs only: socks5://[user[:pass]@]host:port[/][#name] with percent-encoded
        // credentials. Non-standard variants (Base64 userinfo, whole-payload Base64, query params,
        // a path) are rejected rather than imported with mangled credentials.
        private static ServerEntry? ParseSocks5(string link)
        {
            var (rest, name) = SplitFragment(link["socks5://".Length..]);

            // RFC 3986: the authority ends at the first '/' or '?'. Only a lone trailing '/'
            // may follow it.
            if (rest.EndsWith('/'))
                rest = rest[..^1];
            if (rest.IndexOfAny(['/', '?']) >= 0)
                return null;

            string username = string.Empty;
            string password = string.Empty;
            var atIdx = rest.LastIndexOf('@');
            if (atIdx >= 0)
            {
                // Split on the raw ':' so a percent-encoded colon in the username survives.
                var userinfo = rest[..atIdx].Split(':', 2);
                username = Uri.UnescapeDataString(userinfo[0]);
                if (userinfo.Length > 1)
                    password = Uri.UnescapeDataString(userinfo[1]);

                rest = rest[(atIdx + 1)..];
            }

            if (!TrySplitStrictHostPort(rest, out var host, out var port))
                return null;

            return new ServerEntry
            {
                Name       = name,
                Protocol   = "socks",
                Host       = host,
                Port       = port,
                Username   = username,
                Password   = password,
                Network    = "tcp",
                Security   = "none",
                Encryption = string.Empty
            };
        }

        private static bool TrySplitStrictHostPort(string hostPort, out string host, out int port)
        {
            host = string.Empty;
            port = 0;

            // "[ipv6]:port" or "dns-or-ipv4:port". An empty host or port fails the checks below.
            string hostText;
            ReadOnlySpan<char> portText;
            if (hostPort.StartsWith('['))
            {
                var close = hostPort.IndexOf("]:", StringComparison.Ordinal);
                if (close < 0)
                    return false;

                hostText = hostPort[1..close];
                portText = hostPort.AsSpan(close + 2);
                if (Uri.CheckHostName(hostText) != UriHostNameType.IPv6)
                    return false;
            }
            else
            {
                var colonIdx = hostPort.LastIndexOf(':');
                if (colonIdx < 0)
                    return false;

                hostText = hostPort[..colonIdx];
                portText = hostPort.AsSpan(colonIdx + 1);
                if (Uri.CheckHostName(hostText) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
                    return false;
            }

            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
                return false;

            host = hostText;
            return true;
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        internal static string? TryBase64Decode(string input)
        {
            try
            {
                // Normalize URL-safe base64 and fix padding
                input = input.Replace('-', '+').Replace('_', '/');
                var pad = input.Length % 4;
                if (pad == 2)      input += "==";
                else if (pad == 3) input += "=";

                var bytes = Convert.FromBase64String(input);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return null;
            }
        }

        // ── Query string helpers ──────────────────────────────────────────────

        private static (string Body, string Name) SplitFragment(string text)
        {
            var hash = text.IndexOf('#');
            return hash < 0
                ? (text, string.Empty)
                : (text[..hash], Uri.UnescapeDataString(text[(hash + 1)..]));
        }

        private static string LinkName(Uri uri) => Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

        private readonly struct LinkQuery
        {
            private readonly Dictionary<string, string> _values = [with(StringComparer.OrdinalIgnoreCase)];

            public LinkQuery(string query)
            {
                if (query.Length == 0) return;

                foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var separator = part.IndexOf('=');
                    var key = separator < 0 ? part : part[..separator];
                    _values[Uri.UnescapeDataString(key)] = separator < 0
                        ? string.Empty
                        : Uri.UnescapeDataString(part[(separator + 1)..]);
                }
            }

            // Earlier spellings take precedence, even when their value is explicitly empty.
            public string? this[params ReadOnlySpan<string> keys]
            {
                get
                {
                    foreach (var key in keys)
                        if (_values.TryGetValue(key, out var value)) return value;
                    return null;
                }
            }

            public bool AllowInsecure => IsTruthy(this["allowInsecure"]) || IsTruthy(this["insecure"]);
        }

        private static bool IsTruthy(string? value)
            => !string.IsNullOrWhiteSpace(value)
               && (value == "1"
                   || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("yes", StringComparison.OrdinalIgnoreCase));

        private static string NormalizeTrojanNetwork(string network)
        {
            if (string.IsNullOrWhiteSpace(network))
                return "tcp";

            network = network.ToLowerInvariant();
            return network == "original" ? "tcp" : network;
        }

        private static (string host, int port) SplitHostPort(string hostPort)
        {
            // Handle IPv6 [::1]:port
            if (hostPort.StartsWith("["))
            {
                var close = hostPort.IndexOf(']');
                return (hostPort[1..close], int.Parse(hostPort.AsSpan(close + 2)));
            }

            var colon = hostPort.LastIndexOf(':');
            return colon < 0 ? (hostPort, 0) : (hostPort[..colon], int.Parse(hostPort.AsSpan(colon + 1)));
        }
    }
}
