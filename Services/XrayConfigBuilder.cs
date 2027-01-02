using System;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>A built config plus the runtime facts the C# side needs from it.</summary>
    /// <param name="SystemProxyPort">Where SystemProxyService should point. Read back out of the
    /// config rather than from settings, because a profile may have moved the port. Null when the
    /// config has no socks/http inbound on a plain integer port.</param>
    /// <param name="RouteTest">Where the running core answers route tests. Null only when a config
    /// profile declares its own api section.</param>
    /// <param name="DialedHost">The host the core connects to directly: the node's own, or a chain's
    /// entry hop. TUN cleanup is keyed on it.</param>
    public readonly record struct BuiltXrayConfig(
        string Json, int? SystemProxyPort, RouteTestEndpoint? RouteTest, string DialedHost);

    /// <summary>
    /// Builds the xray-core config as JsonObject/JsonArray, since Native AOT rules out
    /// reflection-based serialization.
    /// </summary>
    public static class XrayConfigBuilder
    {
        private const string ProxyOutboundTag      = XrayConfigConstants.ProxyOutboundTag;
        private const string DirectOutboundTag     = XrayConfigConstants.DirectOutboundTag;
        private const string BlockOutboundTag      = XrayConfigConstants.BlockOutboundTag;
        private const string ChainEntryOutboundTag = XrayConfigConstants.ChainEntryOutboundTag;

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true
        };

        /// <param name="apiPort">Loopback port for the route-test API.</param>
        public static BuiltXrayConfig Build(
            ServerEntry server,
            AppSettings settings,
            int apiPort,
            IEnumerable<ServerEntry>? availableServers = null,
            string? profileJson = null)
        {
            var config = profileJson is null
                ? BuildGenerated(settings)
                : ParseProfileOrThrow(profileJson, settings.IsTunMode);

            // Injected last, and for profiles too: the outbounds are the selected node, never a
            // profile's to write.
            var outbounds = BuildOutbounds(
                server, settings, availableServers,
                profileMode: profileJson is not null,
                forwardNonAddressDns: TunBlocksOutsideDns(config),
                dialedServer: out var dialedServer);
            config["outbounds"] = outbounds;

            var routeTest = AddRouteTestApi(config, outbounds, apiPort, settings.IsTunMode);

            return new BuiltXrayConfig(
                config.ToJsonString(JsonOpts),
                ResolveSystemProxyPort(config),
                routeTest,
                dialedServer.Host);
        }

        /// <summary>
        /// Exposes RoutingService on loopback, for the log window's route test. api.listen needs no
        /// inbound or routing rule of its own, so the rest of the config is untouched. Added here
        /// rather than in BuildGenerated so profile templates stay free of it.
        /// </summary>
        private static RouteTestEndpoint? AddRouteTestApi(
            JsonObject config, JsonArray outbounds, int port, bool tunMode)
        {
            if (config.ContainsKey("api")) return null;

            config["api"] = new JsonObject
            {
                ["tag"] = XrayConfigConstants.ApiTag,
                ["listen"] = $"127.0.0.1:{port}",
                ["services"] = new JsonArray("RoutingService"),
            };

            // A profile may tag its inbounds anything, and xray sends unmatched traffic to whichever
            // outbound happens to come first.
            var inboundTag = config["inbounds"] is JsonArray inbounds
                ? ConfigProfileJson.FindRouteTestInboundTag(inbounds, tunMode)
                : null;
            var defaultOutboundTag =
                outbounds.FirstOrDefault() is JsonObject first
                && first["tag"] is JsonValue tag
                && tag.TryGetValue<string>(out var text)
                    ? text
                    : string.Empty;

            return new RouteTestEndpoint(port, inboundTag, defaultOutboundTag);
        }

        /// <summary>
        /// Everything XrayUI generates itself. The empty outbounds only hold that section's place in
        /// the file; Build fills it in.
        /// </summary>
        private static JsonObject BuildGenerated(AppSettings settings)
        {
            var config = new JsonObject
            {
                ["log"] = BuildLog(settings),
                ["dns"] = BuildDns(settings),
                ["inbounds"] = BuildInbounds(settings),
                ["outbounds"] = new JsonArray(),
                ["routing"] = BuildRouting(settings)
            };

            if (IsFakeDnsActive(settings))
            {
                config["fakedns"] = new JsonArray(
                    new JsonObject { ["ipPool"] = XrayConfigConstants.FakeDnsPoolV4, ["poolSize"] = 65535 },
                    new JsonObject { ["ipPool"] = XrayConfigConstants.FakeDnsPoolV6, ["poolSize"] = 65535 });
            }

            return config;
        }

        /// <summary>
        /// The starting point for a new profile: the generated config for the given mode, minus
        /// outbounds. Works before any node is selected.
        /// </summary>
        public static string BuildProfileTemplate(AppSettings settings, bool tunMode)
        {
            // A clone: settings is SettingsService's cached instance.
            var scoped = settings.Clone();
            scoped.IsTunMode = tunMode;

            var template = BuildGenerated(scoped);
            template.Remove("outbounds");

            return template.ToJsonString(JsonOpts);
        }

        /// <summary>
        /// Validates again on the way into a start: the file may have been edited since the editor
        /// checked it, and xray's own parse error would give no hint that a profile caused it.
        /// </summary>
        private static JsonObject ParseProfileOrThrow(string profileJson, bool tunMode)
        {
            var result = ConfigProfileJson.Validate(profileJson, tunMode);
            if (result.Config is not null) return result.Config;

            var detail = result.Detail ?? result.Error.ToString();
            throw new InvalidOperationException(
                Loc.Format("Error_ConfigProfileFailedMsg", ConfigProfileStore.PathFor(tunMode), detail));
        }

        private static int? ResolveSystemProxyPort(JsonObject config) =>
            config["inbounds"] is JsonArray inbounds
                ? ConfigProfileJson.FindSystemProxyPort(inbounds)
                : null;

        private static bool IsFakeDnsActive(AppSettings settings) =>
            settings.IsTunMode && settings.FakeDnsEnabled;

        private static JsonObject BuildLog(AppSettings settings)
        {
            var log = new JsonObject
            {
                // Error log only. The access log ("access" unset = stdout) prints its one
                // [inbound -> outbound] line per connection at any level.
                ["loglevel"] = XrayLogLevel.Normalize(settings.XrayLogLevel)
            };

            if (LogMaskAddress.IsEnabled(settings.LogMaskAddress))
            {
                log["maskAddress"] = settings.LogMaskAddress;
            }

            if (settings.DnsLog)
            {
                log["dnsLog"] = true;
            }

            return log;
        }

        private static JsonArray BuildInbounds(AppSettings settings) =>
            settings.IsTunMode
                ? new JsonArray(BuildTunInbound(settings), BuildMixedInbound(settings))
                : new JsonArray(BuildMixedInbound(settings));

        private static JsonObject BuildMixedInbound(AppSettings settings) => new()
        {
            ["tag"] = XrayConfigConstants.MixedInboundTag,
            ["protocol"] = "socks",
            ["listen"] = settings.AllowLanConnections ? "0.0.0.0" : "127.0.0.1",
            ["port"] = settings.LocalMixedPort,
            ["settings"] = new JsonObject
            {
                ["auth"] = "noauth",
                ["udp"] = true
            },
            ["sniffing"] = XrayInboundSniffing.Create()
        };

        private static JsonObject BuildTunInbound(AppSettings settings)
        {
            // IPv6 is opt-in, so IPv4-only networks keep the leak-free v4-only behaviour.
            var gateway = settings.TunIpv6Enabled
                ? new JsonArray(XrayConfigConstants.TunGatewayV4, XrayConfigConstants.TunGatewayV6)
                : new JsonArray(XrayConfigConstants.TunGatewayV4);
            var autoRoutes = settings.TunIpv6Enabled
                ? new JsonArray(XrayConfigConstants.TunAutoRouteV4, XrayConfigConstants.TunAutoRouteV6)
                : new JsonArray(XrayConfigConstants.TunAutoRouteV4);

            var tunSettings = new JsonObject
            {
                ["name"] = XrayConfigConstants.TunInterfaceName,
                ["mtu"] = XrayConfigConstants.NormalizeTunMtu(settings.TunMtu),
                ["gateway"] = gateway,
                ["autoSystemRoutingTable"] = autoRoutes,
                ["autoOutboundsInterface"] = XrayConfigConstants.TunOutboundInterfaceAuto
            };

            if (IsLeakGuardActive(settings))
            {
                // Windows queries the DNS servers of every interface through that interface, so routes
                // alone do not keep lookups inside the TUN. The "dns" filter blocks those, and the core
                // then requires a resolver on the TUN itself. Its address is nominal: the port-53 lead
                // rule hands every query from tun-in to dns-out.
                tunSettings["dns"] = new JsonArray(XrayConfigConstants.TunDnsV4);
                // "misconfigtun" blocks the IP version that has no route into the TUN, which
                // is IPv6 unless TunIpv6Enabled is on.
                tunSettings["autoSystemWfpBlockLeak"] = new JsonArray("dns", "misconfigtun");
            }

            return new JsonObject
            {
                ["tag"] = XrayConfigConstants.TunInboundTag,
                ["protocol"] = "tun",
                ["settings"] = tunSettings,
                ["sniffing"] = XrayInboundSniffing.Create(
                    fakeDnsEnabled: settings.FakeDnsEnabled,
                    leakGuardActive: IsLeakGuardActive(settings)),
            };
        }

        /// <summary>
        /// True when DNS entering through the TUN is answered by xray's own DNS module (a port-53 rule
        /// to dns-out). FakeDNS needs that to hand out fake IPs, the leak guard because the resolver it
        /// puts on the TUN is nominal.
        /// </summary>
        private static bool IsTunDnsHijacked(AppSettings settings) =>
            IsFakeDnsActive(settings) || IsLeakGuardActive(settings);

        private static bool IsLeakGuardActive(AppSettings settings) =>
            settings.IsTunMode && settings.TunLeakGuardEnabled;

        /// <summary>
        /// True when the config's TUN inbound blocks other programs' DNS outside the TUN, which obliges
        /// dns-out to answer every query type; see <see cref="ApplyDnsForwarding"/>. Read from the
        /// config, because a profile carries the filters in its own inbound whatever the setting says.
        /// </summary>
        private static bool TunBlocksOutsideDns(JsonObject config) =>
            config["inbounds"] is JsonArray inbounds
            && inbounds.OfType<JsonObject>().Any(inbound =>
                IsString(inbound["protocol"], "tun")
                && inbound["settings"] is JsonObject tunSettings
                && tunSettings["autoSystemWfpBlockLeak"] is JsonArray leaks
                && leaks.Any(leak => IsString(leak, "dns")));

        private static bool IsString(JsonNode? node, string expected) =>
            node is JsonValue value
            && value.TryGetValue<string>(out var text)
            && string.Equals(text, expected, StringComparison.OrdinalIgnoreCase);

        /// <param name="profileMode">Emits block and dns-out unconditionally. A profile can name them
        /// in places a scan of its rules would miss (a balancer's selector, a sockopt.dialerProxy), and
        /// xray refuses to start on an unknown tag, while an unused outbound is inert. Has to match
        /// <see cref="ConfigProfileJson.InjectedOutboundTags"/>.</param>
        /// <param name="forwardNonAddressDns">See <see cref="TunBlocksOutsideDns"/>.</param>
        /// <param name="dialedServer">The node the core connects to directly:
        /// <paramref name="server"/> itself, or a chain's entry hop.</param>
        private static JsonArray BuildOutbounds(
            ServerEntry server,
            AppSettings settings,
            IEnumerable<ServerEntry>? availableServers,
            bool profileMode,
            bool forwardNonAddressDns,
            out ServerEntry dialedServer)
        {
            var list = new JsonArray();

            if (server.IsChain)
            {
                var (entryServer, exitServer) = ResolveChainServers(server, availableServers);
                var proxy = BuildProxyOutbound(exitServer, ProxyOutboundTag);
                var chainEntry = BuildProxyOutbound(entryServer, ChainEntryOutboundTag);
                ApplyDialerProxy(proxy, ChainEntryOutboundTag);
                AddNode(list, proxy);
                AddNode(list, chainEntry);
                dialedServer = entryServer;
            }
            else
            {
                AddNode(list, BuildProxyOutbound(server, ProxyOutboundTag));
                dialedServer = server;
            }

            var direct = new JsonObject
            {
                ["tag"] = DirectOutboundTag,
                ["protocol"] = "freedom",
                ["settings"] = new JsonObject()
            };

            AddNode(list, direct);

            // block is needed by TUN's UDP/443 rule and by enabled custom rules that target it
            // (smart mode only). A profile always gets it, see profileMode.
            bool customRulesUseBlock =
                !settings.IsGlobalRouting
                && settings.CustomRules is { } rules
                && rules.Any(r => r.IsEnabled
                                  && r.MatchValues.Count > 0
                                  && r.OutboundTag == BlockOutboundTag);

            if (profileMode || settings.IsTunMode || customRulesUseBlock)
            {
                // Not "blackhole", which the core deprecated in 26.12.22. Without delay 0 the core holds
                // each blocked connection open for 30-90 seconds.
                AddNode(list, new JsonObject
                {
                    ["tag"] = BlockOutboundTag,
                    ["protocol"] = "freedom",
                    ["settings"] = new JsonObject
                    {
                        ["firewall"] = new JsonArray(
                            new JsonObject { ["action"] = "block", ["delay"] = 0 })
                    }
                });
            }

            if (profileMode || IsTunDnsHijacked(settings))
            {
                var dnsOut = new JsonObject
                {
                    ["tag"] = XrayConfigConstants.DnsOutboundTag,
                    ["protocol"] = "dns",
                };

                if (forwardNonAddressDns)
                {
                    ApplyDnsForwarding(dnsOut, settings);
                }

                AddNode(list, dnsOut);
            }

            var outboundInterface = NormalizeTunOutboundInterface(settings.TunOutboundInterface);
            if (settings.IsTunMode && outboundInterface is not null)
            {
                foreach (var outbound in list.OfType<JsonObject>())
                {
                    var tag = outbound["tag"]?.GetValue<string>();
                    if (tag is ProxyOutboundTag or DirectOutboundTag or ChainEntryOutboundTag)
                    {
                        ApplyOutboundInterface(outbound, outboundInterface);
                    }
                }
            }

            return list;
        }

        /// <summary>
        /// Gives dns-out a real upstream for every query type but A/AAAA. Without one the core answers
        /// those other types (TXT, MX, HTTPS...) with an empty success. With the leak guard on, dns-out
        /// is the only resolver other programs can reach, so it has to answer every type. The query's
        /// own destination can't be the upstream: it is the nominal
        /// <see cref="XrayConfigConstants.TunDnsV4"/>.
        ///
        /// These queries are dialed directly rather than routed, so they go through the proxy outbound
        /// explicitly: out the physical adapter they would be the very leak the guard closes. TCP,
        /// because not every proxy protocol carries UDP.
        /// </summary>
        private static void ApplyDnsForwarding(JsonObject dnsOut, AppSettings settings)
        {
            // The hijack rule is explicit, although it restates the core's default for these two
            // types: once any rule exists, an unlisted A/AAAA query would fall through to the
            // forward and skip xray's DNS module.
            var rules = new JsonArray(
                new JsonObject { ["action"] = "hijack", ["qType"] = "1,28" },
                new JsonObject { ["action"] = "direct" });

            dnsOut["settings"] = new JsonObject
            {
                ["rewriteNetwork"] = "tcp",
                ["rewriteAddress"] = ForwardDnsAddress(settings.ProxyDnsServer),
                ["rewritePort"] = 53,
                ["rules"] = rules
            };

            ApplyDialerProxy(dnsOut, ProxyOutboundTag);
        }

        /// <summary>
        /// The user's proxy resolver when it is a bare IP. The dns outbound speaks only classic DNS, and
        /// resolving a host name would need the very resolver being configured, so a DoH/DoT URL or a
        /// name gets the default.
        /// </summary>
        private static string ForwardDnsAddress(string? proxyDnsServer) =>
            IPAddress.TryParse(proxyDnsServer?.Trim(), out var ip) ? ip.ToString() : DefaultProxyDns;

        private const string DefaultProxyDns = "8.8.8.8";

        internal static string? NormalizeTunOutboundInterface(string? interfaceName)
        {
            if (string.IsNullOrWhiteSpace(interfaceName))
                return null;

            var value = interfaceName.Trim();
            return string.Equals(value, XrayConfigConstants.TunOutboundInterfaceAuto, StringComparison.OrdinalIgnoreCase)
                ? null
                : value;
        }

        private static (ServerEntry entryServer, ServerEntry exitServer) ResolveChainServers(
            ServerEntry chain,
            IEnumerable<ServerEntry>? availableServers)
        {
            if (availableServers is null)
            {
                throw new InvalidOperationException(L.Chain_NeedServerList);
            }

            ServerEntry? entryServer = null;
            ServerEntry? exitServer = null;
            foreach (var s in availableServers)
            {
                if (entryServer is null && s.Id == chain.ChainEntryServerId) entryServer = s;
                if (exitServer is null && s.Id == chain.ChainExitServerId) exitServer = s;
                if (entryServer is not null && exitServer is not null) break;
            }

            if (entryServer is null || exitServer is null)
            {
                throw new InvalidOperationException(L.Chain_EndpointMissing);
            }

            // The rule ServerListViewModel.CanRunServer applies to Start and the row menu, so the
            // toolbar sweep, which has no such gate, refuses the same chains.
            if (string.Equals(chain.ChainEntryServerId, chain.ChainExitServerId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(L.ChainProxy_EntryExitSame);
            }

            if (entryServer.IsChain || exitServer.IsChain)
            {
                throw new InvalidOperationException(L.Chain_NoNesting);
            }

            return (entryServer, exitServer);
        }

        /// <summary>
        /// Makes <paramref name="outbound"/> dial through the outbound tagged <paramref name="tag"/>.
        /// The only spelling the core still accepts: outbound "proxySettings" was removed in Xray 26.9.9
        /// and fails config parsing. Unlike the interface pin below, this covers wireguard too.
        /// </summary>
        private static void ApplyDialerProxy(JsonObject outbound, string tag)
        {
            GetOrAddSockopt(outbound)["dialerProxy"] = tag;
        }

        private static void ApplyOutboundInterface(JsonObject outbound, string interfaceName)
        {
            // Wireguard outbounds carry no streamSettings to pin; the process-routing rule stays
            // their only cover.
            var protocol = outbound["protocol"]?.GetValue<string>();
            if (string.Equals(protocol, "wireguard", StringComparison.OrdinalIgnoreCase))
                return;

            GetOrAddSockopt(outbound)["interface"] = interfaceName;
        }

        // Merges, never replaces: a chain's exit outbound can carry both a dialerProxy and a pin.
        private static JsonObject GetOrAddSockopt(JsonObject outbound)
        {
            if (outbound["streamSettings"] is not JsonObject streamSettings)
                outbound["streamSettings"] = streamSettings = [];

            if (streamSettings["sockopt"] is not JsonObject sockopt)
                streamSettings["sockopt"] = sockopt = [];

            return sockopt;
        }

        private static JsonObject BuildProxyOutbound(ServerEntry server, string tag)
        {
            var protocol = server.Protocol.ToLowerInvariant();
            return protocol switch
            {
                "vmess" => BuildVmessOutbound(server, tag),
                "vless" => BuildVlessOutbound(server, tag),
                "hysteria2" => BuildHysteria2Outbound(server, tag),
                "trojan" or "anytls" => BuildPasswordOutbound(server, tag, protocol),
                "socks" or "http" => BuildSocksOrHttpOutbound(server, tag, protocol),
                "wireguard" => BuildWireguardOutbound(server, tag),
                _ => BuildSsOutbound(server, tag)
            };
        }

        // The proxy outbounds below write the core's flat settings. The nested "vnext"/"servers" form
        // was removed in Xray 26.12.22 and fails config parsing there.
        private static JsonObject BuildSsOutbound(ServerEntry server, string tag)
        {
            var stream = new JsonObject { ["network"] = "tcp" };
            ApplyFinalmask(stream, server);
            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "shadowsocks",
                ["settings"] = new JsonObject
                {
                    ["address"] = server.Host,
                    ["port"] = server.Port,
                    ["method"] = server.Encryption,
                    ["password"] = server.Password
                },
                ["streamSettings"] = stream
            };
        }

        private static JsonObject BuildVmessOutbound(ServerEntry server, string tag)
        {
            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "vmess",
                ["settings"] = new JsonObject
                {
                    ["address"] = server.Host,
                    ["port"] = server.Port,
                    ["id"] = server.Uuid,
                    ["security"] = "auto"
                },
                ["streamSettings"] = BuildStreamSettings(server)
            };
        }

        private static JsonObject BuildVlessOutbound(ServerEntry server, string tag)
        {
            var settings = new JsonObject
            {
                ["address"] = server.Host,
                ["port"] = server.Port,
                ["id"] = server.Uuid,
                ["encryption"] = string.IsNullOrEmpty(server.VlessEncryption) ? "none" : server.VlessEncryption
            };

            if (!string.IsNullOrWhiteSpace(server.Flow))
            {
                settings["flow"] = server.Flow;
            }

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "vless",
                ["settings"] = settings,
                ["streamSettings"] = BuildStreamSettings(server)
            };
        }

        private static JsonObject BuildHysteria2Outbound(ServerEntry server, string tag)
        {
            var sni = string.IsNullOrWhiteSpace(server.Sni) ? server.Host : server.Sni;

            // QUIC, so no uTLS fingerprint; the rest of the TLS block is the shared one.
            var tlsSettings = BuildTlsSettings(server, sni);

            var streamSettings = new JsonObject
            {
                ["network"] = "hysteria",
                ["security"] = "tls",
                ["tlsSettings"] = tlsSettings,
                ["hysteriaSettings"] = new JsonObject
                {
                    ["version"] = 2,
                    ["auth"] = server.Password
                }
            };
            ApplyFinalmask(streamSettings, server);

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "hysteria",
                ["settings"] = new JsonObject
                {
                    ["version"] = 2,
                    ["address"] = server.Host,
                    ["port"] = server.Port
                },
                ["streamSettings"] = streamSettings
            };
        }

        private static JsonObject BuildPasswordOutbound(ServerEntry server, string tag, string protocol)
        {
            // anytls only works as TCP under TLS or REALITY; pinned here to cover a hand-edited
            // servers file. The core does not refuse plaintext anytls, and would send
            // sha256(password), which is the credential itself, in the clear.
            var isReality = string.Equals(server.Security, "reality", StringComparison.OrdinalIgnoreCase);
            var stream = protocol == "anytls"
                ? BuildStreamSettings(server, network: "tcp", security: isReality ? "reality" : "tls")
                : BuildStreamSettings(server);

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = protocol,
                ["settings"] = new JsonObject
                {
                    ["address"] = server.Host,
                    ["port"] = server.Port,
                    ["password"] = server.Password
                },
                ["streamSettings"] = stream
            };
        }

        private static JsonObject BuildSocksOrHttpOutbound(ServerEntry server, string tag, string protocol)
        {
            var settings = new JsonObject
            {
                ["address"] = server.Host,
                ["port"] = server.Port,
            };

            // The core authenticates only when "user" is non-empty in this form, so a password
            // without a username is ignored there.
            if (!string.IsNullOrWhiteSpace(server.Username)
                || !string.IsNullOrWhiteSpace(server.Password))
            {
                settings["user"] = server.Username;
                settings["pass"] = server.Password;
            }

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = protocol,
                ["settings"] = settings
            };
        }

        private static JsonObject BuildWireguardOutbound(ServerEntry server, string tag)
        {
            var address = CreateStringArray(
                server.WgLocalAddress.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            var peer = new JsonObject
            {
                ["publicKey"] = server.WgPublicKey,
                ["endpoint"] = FormatEndpoint(server.Host, server.Port),
                ["allowedIPs"] = new JsonArray("0.0.0.0/0", "::/0"),
                ["keepAlive"] = 0
            };
            if (!string.IsNullOrWhiteSpace(server.WgPreSharedKey))
            {
                peer["preSharedKey"] = server.WgPreSharedKey;
            }

            // No domainStrategy: the core removed it from the wireguard outbound. Domain targets
            // are resolved through the tunnel by its remoteDNS, whose default list is kept.
            var settings = new JsonObject
            {
                ["secretKey"] = server.WgPrivateKey,
                ["peers"] = new JsonArray(peer)
            };

            // Omitted when empty: "address": [] would mean zero local addresses, not xray's default.
            if (address.Count > 0)
            {
                settings["address"] = address;
            }

            if (server.WgMtu > 0)
            {
                settings["mtu"] = server.WgMtu;
            }

            var reserved = ParseWireguardReserved(server.WgReserved);
            if (reserved is not null)
            {
                settings["reserved"] = reserved;
            }

            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "wireguard",
                ["settings"] = settings
            };
        }

        /// <summary>Wraps a bare IPv6 literal in brackets so "host:port" stays unambiguous.</summary>
        private static string FormatEndpoint(string host, int port)
        {
            var formatted = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
            return $"{formatted}:{port}";
        }

        /// <summary>
        /// Parses xray's WireGuard reserved bytes into a 3-int JsonArray. Accepts both the integer
        /// form ("209,98,59") and the base64 scalar form ("U4An", common for Cloudflare WARP nodes);
        /// returns null when it resolves to neither exactly three integers nor exactly three bytes.
        /// </summary>
        private static JsonArray? ParseWireguardReserved(string reserved)
        {
            if (string.IsNullOrWhiteSpace(reserved))
                return null;

            var trimmed = reserved.Trim();

            var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts is [var first, var second, var third]
                && int.TryParse(first, out var a)
                && int.TryParse(second, out var b)
                && int.TryParse(third, out var c))
                return new JsonArray(a, b, c);

            Span<byte> bytes = stackalloc byte[3];
            return Convert.TryFromBase64String(trimmed, bytes, out var count) && count == bytes.Length
                ? new JsonArray((int)bytes[0], (int)bytes[1], (int)bytes[2])
                : null;
        }

        /// <summary>
        /// The tlsSettings keys every TLS outbound shares, hysteria2 included. Transport-specific ones
        /// (uTLS fingerprint, ECH) are added by the caller.
        /// </summary>
        private static JsonObject BuildTlsSettings(ServerEntry server, string sni)
        {
            var tlsSettings = new JsonObject
            {
                ["serverName"] = sni,
                ["allowInsecure"] = server.AllowInsecure
            };

            if (!string.IsNullOrWhiteSpace(server.PinnedPeerCertSha256))
            {
                tlsSettings["pinnedPeerCertSha256"] = server.PinnedPeerCertSha256;
            }

            if (server.UseSystemCa)
            {
                tlsSettings["useSystemCA"] = true;
            }

            return tlsSettings;
        }

        // network / security, when given (lowercase), replace the stored Network / Security: for a
        // protocol whose stream shape is fixed rather than chosen by the user.
        private static JsonObject BuildStreamSettings(
            ServerEntry server, string? network = null, string? security = null)
        {
            network ??= string.IsNullOrWhiteSpace(server.Network)
                ? "tcp"
                : server.Network.ToLowerInvariant();
            security ??= string.IsNullOrWhiteSpace(server.Security)
                ? "none"
                : server.Security.ToLowerInvariant();

            var stream = new JsonObject
            {
                ["network"] = network,
                ["security"] = security
            };

            if (security == "tls")
            {
                // CDN/tunnel nodes (Host header != connect address) need the SNI to match the
                // Host header when no explicit SNI is given, or the edge can't route the TLS
                // handshake. Same fallback rule as v2rayN; only ws/xhttp carry a Host header.
                var hostHeader = network is "ws" or "xhttp" ? server.WsHost : null;
                var sni = !string.IsNullOrWhiteSpace(server.Sni) ? server.Sni
                    : !string.IsNullOrWhiteSpace(hostHeader) ? hostHeader
                    : server.Host;
                var tlsSettings = BuildTlsSettings(server, sni);
                // TCP-based transports only, so it isn't in the shared builder.
                tlsSettings["fingerprint"] =
                    string.IsNullOrWhiteSpace(server.Fingerprint) ? "chrome" : server.Fingerprint;

                if (string.Equals(server.Protocol, "vless", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(server.EchConfigList))
                {
                    // No echForceQuery beside it; see ServerEntry.EchForceQuery.
                    tlsSettings["echConfigList"] = server.EchConfigList;
                }

                stream["tlsSettings"] = tlsSettings;
            }
            else if (security == "reality")
            {
                var sni = string.IsNullOrWhiteSpace(server.Sni) ? server.Host : server.Sni;
                var fingerprint = string.IsNullOrWhiteSpace(server.Fingerprint) ? "chrome" : server.Fingerprint;
                var spiderX = string.IsNullOrWhiteSpace(server.SpiderX) ? "/" : server.SpiderX;

                stream["realitySettings"] = new JsonObject
                {
                    ["serverName"] = sni,
                    ["fingerprint"] = fingerprint,
                    ["publicKey"] = server.PublicKey,
                    ["shortId"] = server.ShortId,
                    ["spiderX"] = spiderX
                };
            }

            if (network == "grpc")
                stream["grpcSettings"] = new JsonObject { ["serviceName"] = server.Path };
            else if (network is "ws" or "xhttp")
            {
                // Both use a standalone host key. The older headers.Host is deprecated.
                var settings = new JsonObject { ["path"] = server.Path };
                if (!string.IsNullOrWhiteSpace(server.WsHost))
                    settings["host"] = server.WsHost;

                if (network == "xhttp")
                    ApplyXhttpOptions(settings, server);
                stream[network == "ws" ? "wsSettings" : "xhttpSettings"] = settings;
            }

            ApplyFinalmask(stream, server);
            return stream;
        }

        private static void ApplyXhttpOptions(JsonObject settings, ServerEntry server)
        {
            var mode = XhttpSettings.NormalizeMode(server.XhttpMode);

            if (FinalmaskJson.Parse(server.XhttpExtra) is JsonObject extra)
            {
                NormalizeXhttpDownloadSettings(extra);
                settings["extra"] = extra;

                // xray refuses stream-one combined with a download split ("Can not use
                // "downloadSettings" in "stream-one" mode"). Keep the split, which states the
                // intent, and omit the mode: auto picks a compatible one.
                if (mode == XhttpSettings.StreamOne && extra["downloadSettings"] is JsonObject)
                {
                    mode = string.Empty;
                }
            }

            if (!string.IsNullOrEmpty(mode))
            {
                settings["mode"] = mode;
            }
        }

        private static void ApplyFinalmask(JsonObject streamSettings, ServerEntry server)
        {
            if (FinalmaskJson.Parse(server.Finalmask) is JsonObject root)
            {
                FinalmaskJson.TranslateLegacyUdpHop(root);
                streamSettings["finalmask"] = root;
            }
        }

        // v2board panels emit v2rayN-compact downloadSettings inside extra ({"server","servername","path","port"}),
        // but xray-core wants a StreamConfig-shaped object (address + network/security/tlsSettings/xhttpSettings).
        // xray silently ignores the unknown compact keys, leaving address empty — the download leg never comes up
        // even though `-test` reports Configuration OK. Translated at emit time only, so the stored/shared extra
        // stays byte-faithful to what the subscription sent.
        private static void NormalizeXhttpDownloadSettings(JsonObject extra)
        {
            if (extra["downloadSettings"] is not JsonObject download)
                return;

            var isCompact = download["server"] is not null
                || download["servername"] is not null
                || download["path"] is not null;
            if (!isCompact)
                return;

            if (download["address"] is null && download["server"] is JsonNode address)
            {
                // Detach before re-parenting — JsonNode enforces a single parent.
                download.Remove("server");
                download["address"] = address;
            }

            download["network"] ??= "xhttp";

            if (download["xhttpSettings"] is null && download["path"] is JsonNode path)
            {
                download.Remove("path");
                // The download leg carries no mode — only the upload leg negotiates it.
                download["xhttpSettings"] = new JsonObject { ["path"] = path };
            }

            if (download["tlsSettings"] is null && download["servername"] is JsonNode serverName)
            {
                download.Remove("servername");
                download["security"] ??= "tls";
                download["tlsSettings"] = new JsonObject { ["serverName"] = serverName };
            }
        }

        private static JsonObject BuildRouting(AppSettings settings)
        {
            // Global mode ignores AdvancedRouting and the default template: after the TUN lead rules
            // everything goes to the proxy.
            if (settings.IsGlobalRouting)
            {
                return BuildGlobalRouting(settings);
            }

            // AdvancedRouting, if set, replaces the default template. BuildSmartRules puts the TUN
            // lead rules first, so a bad advanced JSON can't lock the user out of TUN-required
            // traffic.
            var baseRouting = settings.AdvancedRouting?.DeepClone().AsObject()
                ?? BuildDefaultRoutingTemplate(settings);

            var baseRules = baseRouting["rules"] as JsonArray ?? [];
            var rules = BuildSmartRules(settings, baseRules);
            baseRouting["rules"] = rules;
            baseRouting["domainStrategy"] ??= RoutingDomainStrategy.AsIs;

            // IPIfNonMatch resolves a domain only once no rule has matched it, which a closing
            // catch-all never lets happen. One to the proxy can go: unmatched traffic takes the first
            // outbound, which is the proxy too.
            if (IsString(baseRouting["domainStrategy"], RoutingDomainStrategy.IPIfNonMatch)
                && rules is [.., JsonObject last]
                && IsCatchAllRule(last)
                && ConfigProfileJson.AsString(last["outboundTag"]) == ProxyOutboundTag)
            {
                rules.RemoveAt(rules.Count - 1);
            }

            return baseRouting;
        }

        /// <summary>
        /// A rule's conditions with their values, without the keys that only name the rule or its target.
        /// The core takes an array or one comma-separated string; any other value is kept whole.
        /// </summary>
        internal static IEnumerable<(string Key, List<string> Values)> RuleConditions(JsonObject rule)
        {
            foreach (var (key, value) in rule)
            {
                if (value is null || key is "type" or "ruleTag" or "outboundTag" or "balancerTag")
                    continue;

                List<string> values = value switch
                {
                    JsonArray array =>
                        [.. array.Select(item => AsText(item).Trim()).Where(item => item.Length > 0)],
                    _ when ConfigProfileJson.AsString(value) is { } text =>
                        [.. text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)],
                    _ => [value.ToJsonString()],
                };

                if (values.Count > 0)
                    yield return (key, values);
            }
        }

        internal static string AsText(JsonNode? node) =>
            ConfigProfileJson.AsString(node) ?? node?.ToJsonString() ?? string.Empty;

        /// <summary>Whether a rule matches all traffic: both networks, and no other condition.</summary>
        public static bool IsCatchAllRule(JsonObject rule) =>
            RuleConditions(rule).ToList() is [("network", var networks)]
            && networks.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals((string[])["tcp", "udp"]);

        private static JsonObject BuildGlobalRouting(AppSettings settings)
        {
            var rules = new JsonArray();
            AppendTunLeadRules(rules, settings);

            AppendTunUdp443BlockRule(rules, settings);
            AddDefaultProxyFallbackRule(rules);

            return new JsonObject
            {
                ["domainStrategy"] = RoutingDomainStrategy.AsIs,
                ["rules"] = rules
            };
        }

        /// <summary>
        /// CustomRules go ahead of AdvancedRouting's own rules. While TUN mode blocks UDP/443, the
        /// process rules of both are promoted in front of that block, so an explicit per-process bypass
        /// for a QUIC client isn't shadowed by it. An advanced process rule then also precedes custom
        /// domain and IP rules.
        /// </summary>
        private static JsonArray BuildSmartRules(AppSettings settings, JsonArray baseRules)
        {
            var rules = new JsonArray();
            AppendTunLeadRules(rules, settings);

            if (IsTunQuicBlocked(settings))
            {
                AddCustomRules(rules, settings.CustomRules, IsProcessCustomRule);
                AddClonedRules(rules, baseRules, IsProcessRoutingRule);
                AppendTunUdp443BlockRule(rules, settings);
                AddCustomRules(rules, settings.CustomRules, rule => !IsProcessCustomRule(rule));
                AddClonedRules(rules, baseRules, rule => !IsProcessRoutingRule(rule));
            }
            else
            {
                AddCustomRules(rules, settings.CustomRules, _ => true);
                AddClonedRules(rules, baseRules, _ => true);
            }

            return rules;
        }

        /// <summary>
        /// The rules that must stay ahead of user and advanced ones in TUN mode: DNS capture first,
        /// when FakeDNS or the leak guard needs it, then xray/self direct.
        /// </summary>
        private static void AppendTunLeadRules(JsonArray rules, AppSettings settings)
        {
            if (!settings.IsTunMode) return;

            if (IsTunDnsHijacked(settings))
            {
                // Ahead of the self/xray rule, or DNS from the TUN would be forwarded upstream
                // instead of answered by xray.
                AddNode(rules, new JsonObject
                {
                    ["type"] = "field",
                    ["inboundTag"] = new JsonArray(XrayConfigConstants.TunInboundTag),
                    ["port"] = "53",
                    ["outboundTag"] = XrayConfigConstants.DnsOutboundTag,
                });
            }

            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = DirectOutboundTag,
                // Keep the plain process-name fallback as well as Xray's path sugars. Process
                // attribution for a second helper core can occasionally lack the full path.
                ["process"] = new JsonArray("self/", "xray/", "xray")
            });
        }

        private static bool IsTunQuicBlocked(AppSettings settings) =>
            settings is { IsTunMode: true, TunQuicBlockEnabled: true };

        private static void AppendTunUdp443BlockRule(JsonArray rules, AppSettings settings)
        {
            if (!IsTunQuicBlocked(settings)) return;

            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = BlockOutboundTag,
                ["network"] = "udp",
                ["port"] = "443"
            });
        }

        private static void AddCustomRules(
            JsonArray rules,
            IEnumerable<CustomRoutingRule>? customRules,
            Func<CustomRoutingRule, bool> predicate)
        {
            if (customRules is null) return;

            foreach (var rule in customRules)
            {
                if (!rule.IsEnabled || rule.MatchValues.Count == 0 || !predicate(rule))
                    continue;

                AddNode(rules, CustomRuleToJsonObject(rule));
            }
        }

        private static void AddClonedRules(
            JsonArray rules,
            JsonArray sourceRules,
            Func<JsonNode?, bool> predicate)
        {
            foreach (var rule in sourceRules)
            {
                if (rule is null || !predicate(rule))
                    continue;

                AddNode(rules, rule.DeepClone());
            }
        }

        private static bool IsProcessCustomRule(CustomRoutingRule rule) => rule.Type == "process";

        private static bool IsProcessRoutingRule(JsonNode? rule) =>
            rule is JsonObject ruleObject && ruleObject["process"] is not null;

        /// <summary>
        /// The default smart-mode routing: Google to the proxy, the region's domestic geosite/geoip and
        /// private addresses direct, everything else to the proxy. Also the seed of
        /// settings.AdvancedRouting.
        /// </summary>
        public static JsonObject BuildDefaultRoutingTemplate(AppSettings settings)
        {
            var rules = new JsonArray();

            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = ProxyOutboundTag,
                ["domain"] = new JsonArray("geosite:google")
            });
            var (geositeDomestic, geoipDomestic) = RegionGeoTokens(settings.RoutingRegion);
            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = DirectOutboundTag,
                ["domain"] = new JsonArray(geositeDomestic, "geosite:private")
            });
            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = DirectOutboundTag,
                ["ip"] = new JsonArray(geoipDomestic, "geoip:private")
            });
            AddDefaultProxyFallbackRule(rules);

            return new JsonObject
            {
                ["domainStrategy"] = RoutingDomainStrategy.Normalize(settings.RoutingDomainStrategy),
                ["rules"] = rules
            };
        }

        private static void AddDefaultProxyFallbackRule(JsonArray rules)
        {
            AddNode(rules, new JsonObject
            {
                ["type"] = "field",
                ["outboundTag"] = ProxyOutboundTag,
                ["network"] = "tcp,udp"
            });
        }

        /// <summary>
        /// A region's domestic geosite/geoip tokens. The shipped geosite.dat (Loyalsoldier) has no bare
        /// geosite:ru / geosite:ir, only the category-* lists.
        /// </summary>
        private static (string geosite, string geoip) RegionGeoTokens(string? region) => region switch
        {
            "ru" => ("geosite:category-ru", "geoip:ru"),
            "ir" => ("geosite:category-ir", "geoip:ir"),
            _    => ("geosite:cn", "geoip:cn"),
        };

        /// <summary>
        /// The region's "direct" resolver when the user hasn't set one: AliDNS for CN (over 114DNS
        /// because it supports EDNS Client Subnet), Yandex and Shecan for RU and IR. The same with and
        /// without TUN: DNS is split-horizon either way.
        /// </summary>
        private static string DefaultDirectDns(string? region) => region switch
        {
            "ru" => "77.88.8.8",
            "ir" => "178.22.122.100",
            _    => "223.5.5.5",
        };

        private static JsonObject CustomRuleToJsonObject(CustomRoutingRule rule) => new()
        {
            ["type"] = "field",
            ["outboundTag"] = rule.OutboundTag,
            [rule.Type is "ip" or "process" ? rule.Type : "domain"] = CreateStringArray(rule.MatchValues),
        };

        private static JsonObject BuildDns(AppSettings settings)
        {
            var (geositeDomestic, _) = RegionGeoTokens(settings.RoutingRegion);
            var directDns = settings.DirectDnsServer ?? DefaultDirectDns(settings.RoutingRegion);
            var proxyDns = settings.ProxyDnsServer ?? DefaultProxyDns;

            var directEntry = new JsonObject
            {
                ["address"]      = directDns,
                ["domains"]      = new JsonArray(geositeDomestic, "geosite:private"),
                ["skipFallback"] = true,
            };

            var proxyEntry = new JsonObject
            {
                ["address"] = proxyDns,
            };

            var servers = new JsonArray(directEntry, proxyEntry);
            if (IsFakeDnsActive(settings))
            {
                // First, so initial client lookups get fake IPs. The real entries below handle
                // outbound-side resolution, once sniffing has recovered the domain.
                servers.Insert(0, XrayConfigConstants.FakeDnsServerTag);
            }

            return new JsonObject
            {
                ["servers"]       = servers,
                ["queryStrategy"] = settings.DnsQueryStrategy,
                ["disableCache"]  = !settings.DnsCacheEnabled
            };
        }

        private static JsonArray CreateStringArray(IEnumerable<string> values)
        {
            JsonArray array = [];
            foreach (var value in values)
                AddNode(array, value);

            return array;
        }

        // Bind to Add(JsonNode) so a JsonObject never selects the reflection-based Add<T>.
        private static void AddNode(JsonArray array, JsonNode? node) => array.Add(node);

        private const string SpeedtestOutboundTagPrefix = "out-";

        // A chain's entry hop is tagged after its node's outbound ("out-3" → "out-3-entry"), so a
        // rejection the core pins on the hop still maps back to the node (SpeedtestEntryIndex).
        private const string SpeedtestChainEntryTagSuffix = "-entry";

        /// <summary>
        /// The index of the node an outbound tag of a <see cref="BuildSpeedtestConfig"/> config was
        /// built for, a chain's entry hop included, or -1 for any other tag.
        /// </summary>
        public static int SpeedtestEntryIndex(string? outboundTag)
        {
            if (outboundTag is null
                || !outboundTag.StartsWith(SpeedtestOutboundTagPrefix, StringComparison.Ordinal))
                return -1;

            var digits = outboundTag.AsSpan(SpeedtestOutboundTagPrefix.Length);
            if (digits.EndsWith(SpeedtestChainEntryTagSuffix, StringComparison.Ordinal))
                digits = digits[..^SpeedtestChainEntryTagSuffix.Length];

            return int.TryParse(
                digits,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var index)
                ? index
                : -1;
        }

        /// <summary>
        /// The nodes that carry <paramref name="server"/>'s traffic, resolved as the live config does:
        /// the node itself, or a chain's exit hop dialing through its entry hop. False for a chain that
        /// can't run, so a latency probe fails that node alone instead of the whole speed-test config.
        /// </summary>
        public static bool TryResolveHops(
            ServerEntry server,
            IEnumerable<ServerEntry> availableServers,
            out ServerEntry exit,
            out ServerEntry? chainEntry)
        {
            exit = server;
            chainEntry = null;
            if (!server.IsChain)
                return true;

            try
            {
                (chainEntry, exit) = ResolveChainServers(server, availableServers);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>
        /// True when the core is certain to refuse <paramref name="server"/>'s outbound as a plaintext
        /// proxy (<see cref="PlaintextProxyRule"/>). One that fails to build counts as not certain:
        /// <see cref="BuildSpeedtestConfig"/> meets the same error and reports it.
        /// </summary>
        public static bool IsRefusedAsPlaintext(ServerEntry server)
        {
            try
            {
                // Only VLESS or Trojan without stream security can be refused, so only those get an
                // outbound built. Should this skip go stale, it costs the probe one core restart.
                if (server.Protocol.ToLowerInvariant() is not ("vless" or "trojan")
                    || !(string.IsNullOrWhiteSpace(server.Security) || server.Security.ToLowerInvariant() == "none"))
                    return false;

                return PlaintextProxyRule.IsRefused(BuildProxyOutbound(server, SpeedtestOutboundTagPrefix));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// The config for the "real delay" test: one socks inbound per node, routed 1:1 (in-{i} →
        /// out-{i}) to its outbound. A chain's out-{i} is the exit hop dialing through out-{i}-entry, as
        /// in the live config. No TUN, DNS or fakedns.
        /// </summary>
        /// <param name="nodes">Each node with its local socks port and resolved hops.</param>
        /// <param name="outboundInterface">Physical interface to pin every proxy outbound to, or null.
        /// Needed while another xray owns a full-route TUN, which would capture this core's connections
        /// and loop them. Resolve the "auto" sentinel first, with
        /// <see cref="TunService.ResolveOutboundInterface"/>.</param>
        public static string BuildSpeedtestConfig(
            IReadOnlyList<SpeedtestNode> nodes,
            string? outboundInterface)
        {
            var inbounds = new JsonArray();
            var outbounds = new JsonArray();
            var rules = new JsonArray();

            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                var inTag = $"in-{i}";
                var outTag = $"{SpeedtestOutboundTagPrefix}{i}";

                AddNode(inbounds, new JsonObject
                {
                    ["tag"] = inTag,
                    ["protocol"] = "socks",
                    ["listen"] = "127.0.0.1",
                    ["port"] = node.Port,
                    ["settings"] = new JsonObject
                    {
                        ["auth"] = "noauth",
                        ["udp"] = false
                    }
                });

                var outbound = BuildProxyOutbound(node.Exit, outTag);
                if (outboundInterface is not null)
                {
                    ApplyOutboundInterface(outbound, outboundInterface);
                }
                AddNode(outbounds, outbound);

                // The exit hop above dials through the entry hop, which is pinned as well.
                if (node.ChainEntry is { } entryServer)
                {
                    var entryTag = outTag + SpeedtestChainEntryTagSuffix;
                    ApplyDialerProxy(outbound, entryTag);
                    var entry = BuildProxyOutbound(entryServer, entryTag);
                    if (outboundInterface is not null)
                    {
                        ApplyOutboundInterface(entry, outboundInterface);
                    }
                    AddNode(outbounds, entry);
                }

                AddNode(rules, new JsonObject
                {
                    ["type"] = "field",
                    ["inboundTag"] = new JsonArray(inTag),
                    ["outboundTag"] = outTag
                });
            }

            // Freedom fallback so any unmatched traffic inside the core has somewhere to go.
            AddNode(outbounds, new JsonObject
            {
                ["tag"] = DirectOutboundTag,
                ["protocol"] = "freedom",
                ["settings"] = new JsonObject()
            });

            var config = new JsonObject
            {
                // Keep ≥ warning visibility: XrayReadySignal needs the "started" line.
                ["log"] = new JsonObject { ["loglevel"] = "warning" },
                ["inbounds"] = inbounds,
                ["outbounds"] = outbounds,
                ["routing"] = new JsonObject
                {
                    ["domainStrategy"] = "AsIs",
                    ["rules"] = rules
                }
            };

            return config.ToJsonString(JsonOpts);
        }
    }
}
