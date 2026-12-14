using System;
using System.Text;
using System.Text.Json.Nodes;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>
    /// Produces standard share links from a ServerEntry.
    /// Exact inverse of NodeLinkParser — formats are kept in sync.
    /// Returns null for unsupported protocols or entries missing required fields.
    /// </summary>
    public static class NodeLinkSerializer
    {
        public static string? ToLink(ServerEntry server)
        {
            if (server is null) return null;

            return (server.Protocol?.ToLowerInvariant()) switch
            {
                "ss"        => ToSsLink(server),
                "vmess"     => ToVmessLink(server),
                "vless"     => ToVlessLink(server),
                "hysteria2" => ToHysteria2Link(server),
                "trojan"    => ToTrojanLink(server),
                "anytls"    => ToAnyTlsLink(server),
                "socks"     => ToSocks5Link(server),
                _           => null
            };
        }

        // ── Shadowsocks (SIP002) ──────────────────────────────────────────────

        private static string? ToSsLink(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Encryption) || string.IsNullOrEmpty(s.Password))
                return null;

            // Standard (padded) Base64 of "method:password"
            var userinfo = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{s.Encryption}:{s.Password}"));

            return $"ss://{userinfo}@{FormatHost(s.Host)}:{s.Port}{FormatFragment(s.Name)}";
        }

        // ── VMess ─────────────────────────────────────────────────────────────

        private static string? ToVmessLink(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Uuid)) return null;

            // "tls" when security == tls, else empty — mirrors ParseVmess reading
            var tls = s.Security?.ToLowerInvariant() == "tls" ? "tls" : "";

            var payload = new JsonObject
            {
                ["v"] = "2",
                ["ps"] = s.Name ?? string.Empty,
                ["add"] = s.Host ?? string.Empty,
                ["port"] = s.Port,
                ["id"] = s.Uuid ?? string.Empty,
                ["aid"] = s.AlterId,
                ["net"] = string.IsNullOrEmpty(s.Network) ? "tcp" : s.Network,
                ["type"] = "none",
                ["host"] = s.WsHost ?? string.Empty,
                ["path"] = s.Path ?? string.Empty,
                ["tls"] = tls,
                ["sni"] = s.Sni ?? string.Empty,
                ["fp"] = s.Fingerprint ?? string.Empty,
                ["fm"] = FinalmaskJson.NormalizeForShare(s.Finalmask),
                // IsTruthy("1") = true, IsTruthy("") = false — clean round-trip
                ["allowInsecure"] = s.AllowInsecure ? "1" : ""
            };

            var json   = payload.ToJsonString();
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            return $"vmess://{base64}";
        }

        // ── VLESS ─────────────────────────────────────────────────────────────

        private static string? ToVlessLink(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Uuid)) return null;

            var security = string.IsNullOrEmpty(s.Security) ? "none" : s.Security.ToLowerInvariant();
            var network  = string.IsNullOrEmpty(s.Network)  ? "tcp"  : s.Network.ToLowerInvariant();

            var link = new LinkBuilder("vless", s.Uuid, s.Host, s.Port);
            link.Add("type", network);
            link.Add("security", security);

            // TLS / Reality shared params
            if (security is "tls" or "reality")
            {
                link.Add("sni", s.Sni);
                link.Add("fp", s.Fingerprint);
                if (s.AllowInsecure)
                    link.Add("allowInsecure", "1");
            }

            if (security == "tls" && !string.IsNullOrWhiteSpace(s.EchConfigList))
            {
                link.Add("echConfigList", s.EchConfigList);
                link.Add("echForceQuery", EchSettings.NormalizeForceQuery(s.EchForceQuery));
            }

            if (security == "reality")
                link.AddReality(s);

            // Transport params
            if (network is "ws" or "grpc" or "xhttp")
                link.Add("path", s.Path);

            if (network is "ws" or "xhttp")
                link.Add("host", s.WsHost);

            if (network == "xhttp")
            {
                link.Add("mode", XhttpSettings.NormalizeMode(s.XhttpMode));
                link.Add("extra", FinalmaskJson.NormalizeForShare(s.XhttpExtra));
            }

            // VLESS-level encryption (Xray PR #5067). Always emit, matching v2rayN parity & spec.
            var vlessEnc = string.IsNullOrEmpty(s.VlessEncryption) ? "none" : s.VlessEncryption;
            link.Add("encryption", vlessEnc);

            // VLESS flow (xtls-rprx-vision etc.)
            link.Add("flow", s.Flow);
            link.Add("fm", FinalmaskJson.NormalizeForShare(s.Finalmask));

            return link.Build(s.Name);
        }

        // ── Hysteria2 ─────────────────────────────────────────────────────────

        private static string? ToHysteria2Link(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Password)) return null;

            var link = new LinkBuilder("hysteria2", s.Password, s.Host, s.Port);

            // Everything the mask can express as a dedicated link parameter is lifted out by
            // FinalmaskJson; whatever is left rides along in fm=. This method only maps the
            // results onto query keys.
            var (hasSalamanderObfs, obfsPassword, mask) =
                FinalmaskJson.TakeHysteria2Salamander(FinalmaskJson.NormalizeForShare(s.Finalmask));
            var (hopPorts, finalmask) = FinalmaskJson.TakeHysteria2UdpHop(mask);

            link.Add("sni", s.Sni);
            if (s.AllowInsecure)
                link.Add("insecure", "1");
            link.Add("pinSHA256", s.PinnedPeerCertSha256);
            if (hasSalamanderObfs)
            {
                link.Add("obfs", "salamander");
                link.Add("obfs-password", obfsPassword, includeEmpty: true);
            }
            link.Add("mport", hopPorts);
            link.Add("fm", finalmask);

            return link.Build(s.Name);
        }

        // ── Trojan ───────────────────────────────────────────────────────────

        private static string? ToTrojanLink(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Password)) return null;

            var network = string.IsNullOrEmpty(s.Network) ? "tcp" : s.Network.ToLowerInvariant();
            var security = string.IsNullOrEmpty(s.Security) ? "tls" : s.Security.ToLowerInvariant();

            var link = new LinkBuilder("trojan", s.Password, s.Host, s.Port > 0 ? s.Port : 443);
            if (network != "tcp")
                link.Add("type", network);
            if (security != "tls")
                link.Add("security", security);
            link.Add("sni", s.Sni);
            link.Add("fp", s.Fingerprint);
            if (s.AllowInsecure)
                link.Add("allowInsecure", "1");
            link.Add(network == "grpc" ? "serviceName" : "path", s.Path);
            if (network == "ws")
                link.Add("host", s.WsHost);
            link.Add("fm", FinalmaskJson.NormalizeForShare(s.Finalmask));

            // Legacy links with only an unused WS host still end the authority with '?'.
            return link.Build(s.Name, keepEmptyQuery: !string.IsNullOrEmpty(s.WsHost));
        }

        // ── AnyTLS ────────────────────────────────────────────────────────────

        private static string? ToAnyTlsLink(ServerEntry s)
        {
            if (string.IsNullOrEmpty(s.Password)) return null;

            bool isReality = string.Equals(s.Security, "reality", StringComparison.OrdinalIgnoreCase);

            var link = new LinkBuilder("anytls", s.Password, s.Host, s.Port > 0 ? s.Port : 443);

            // sni + insecure are the whole official anytls scheme; security=reality (with pbk/sid/
            // spx) and fp/hpkp/fm are appended only when set, so a plain TLS node still shares
            // as a stock-compatible link while reality and finalmask survive a round-trip.
            // Reality must be explicit; TLS is the scheme's default and stays implicit.
            if (isReality)
                link.Add("security", "reality");
            link.Add("sni", s.Sni);
            link.Add("fp", s.Fingerprint);
            if (isReality)
            {
                link.AddReality(s);
            }
            else
            {
                // hpkp, not pinSHA256: it is the key mihomo reads, and a client that drops the
                // pin of an insecure=1 link verifies nothing. mihomo takes one digest only and
                // refuses a comma-separated list, which fails closed rather than losing the pin.
                link.Add("hpkp", s.PinnedPeerCertSha256);
            }
            if (s.AllowInsecure)
                link.Add("insecure", "1");
            link.Add("fm", FinalmaskJson.NormalizeForShare(s.Finalmask));

            return link.Build(s.Name);
        }

        // ── SOCKS5 ────────────────────────────────────────────────────────────

        private static string? ToSocks5Link(ServerEntry s)
        {
            if (string.IsNullOrWhiteSpace(s.Host) || s.Port is < 1 or > 65535)
                return null;

            var auth = string.IsNullOrEmpty(s.Username) && string.IsNullOrEmpty(s.Password)
                ? string.Empty
                : $"{Uri.EscapeDataString(s.Username ?? string.Empty)}:{Uri.EscapeDataString(s.Password ?? string.Empty)}@";
            return $"socks5://{auth}{FormatHost(s.Host)}:{s.Port}{FormatFragment(s.Name)}";
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>Wraps bare IPv6 addresses (containing ':') in brackets for URI use.</summary>
        internal static string FormatHost(string? host)
        {
            if (string.IsNullOrEmpty(host)) return string.Empty;
            return host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        }

        private static string FormatFragment(string? name) =>
            string.IsNullOrEmpty(name) ? string.Empty : $"#{Uri.EscapeDataString(name)}";

        // Query parameters stay in insertion order. Emit the separator only when a
        // value is written, including an explicitly empty obfs password.
        private sealed class LinkBuilder(string scheme, string userInfo, string? host, int port)
        {
            private readonly StringBuilder _link = new StringBuilder()
                .Append($"{scheme}://{Uri.EscapeDataString(userInfo)}@{FormatHost(host)}:{port}");
            private bool _hasQuery;

            public void Add(string key, string? value, bool includeEmpty = false)
            {
                if (!includeEmpty && string.IsNullOrEmpty(value)) return;

                _link.Append(_hasQuery ? '&' : '?').Append(key).Append('=')
                    .Append(Uri.EscapeDataString(value ?? string.Empty));
                _hasQuery = true;
            }

            public void AddReality(ServerEntry server)
            {
                Add("pbk", server.PublicKey);
                Add("sid", server.ShortId);
                Add("spx", server.SpiderX);
            }

            public string Build(string? name, bool keepEmptyQuery = false)
            {
                if (keepEmptyQuery && !_hasQuery) _link.Append('?');
                return _link.Append(FormatFragment(name)).ToString();
            }
        }
    }
}
