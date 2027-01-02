using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XrayUI.Services;

namespace XrayUI.Models
{
    public class AppSettings
    {
        /// <summary>
        /// Marks what <see cref="XrayUI.Services.SettingsService.LoadSettingsAsync"/> hands back when
        /// settings.json can't be read or parsed: a copy of the last settings it could read, or else
        /// defaults. SaveSettingsAsync refuses to write it over the file. The mark sits on the instance,
        /// not the service: a caller can hold one across seconds of awaits, and by then a later load,
        /// after the user repaired the file, would have cleared a flag there.
        /// </summary>
        [JsonIgnore]
        internal bool IsFailedLoadFallback { get; set; }

        /// <summary>Set by a factory reset and by going back to the built-in routing rules: what was
        /// cleared on purpose must stay empty on subsequent launches, even when an exported backup
        /// remains in Import. Manual restore is still allowed.</summary>
        public bool SkipInitialImport { get; set; }

        public int LocalMixedPort { get; set; } = 16890;
        /// <summary>When true, the local socks/http inbound listens on 0.0.0.0 instead of
        /// 127.0.0.1 so other devices on the LAN can use this machine as a proxy.</summary>
        public bool AllowLanConnections { get; set; }
        /// <summary>"smart" | "global"</summary>
        public string RoutingMode { get; set; } = "smart";
        /// <summary>Any <see cref="RoutingMode"/> but "global" routes as smart.</summary>
        [JsonIgnore]
        public bool IsGlobalRouting => RoutingMode == "global";
        /// <summary>Domestic region treated as direct in smart routing: "cn" | "ru" | "ir".
        /// Maps to geosite/geoip tokens in <see cref="XrayUI.Services.XrayConfigBuilder"/>.</summary>
        public string RoutingRegion { get; set; } = "cn";
        /// <summary>domainStrategy of the built-in smart-mode rules; <see cref="AdvancedRouting"/> has
        /// its own. Values from <see cref="XrayUI.Services.RoutingDomainStrategy"/>.</summary>
        public string RoutingDomainStrategy { get; set; } = "AsIs";
        public bool IsTunMode { get; set; }
        public string? LastTunServerHost { get; set; }
        public int TunMtu { get; set; } = XrayConfigConstants.TunMtuDefault;
        public string TunOutboundInterface { get; set; } = XrayConfigConstants.TunOutboundInterfaceAuto;
        /// <summary>Route IPv6 (::/0) through the TUN adapter too. Opt-in; off by default to avoid
        /// IPv6 leak / Happy-Eyeballs stalls on IPv4-only networks.</summary>
        public bool TunIpv6Enabled { get; set; }
        /// <summary>Have the core add Windows Filtering Platform filters that keep other
        /// programs' DNS, and the IP version the TUN does not route, from leaving outside the
        /// TUN (autoSystemWfpBlockLeak "dns" + "misconfigtun"). Opt-in: the filters also cut off
        /// other VPNs' DNS, VM NAT name resolution and captive-portal sign-in while TUN is up.</summary>
        public bool TunLeakGuardEnabled { get; set; }
        /// <summary>Block UDP 443 in TUN mode, in smart and global routing alike, so that browsers fall
        /// back from QUIC to TCP: many nodes don't relay UDP. Switched off in the rules window.</summary>
        public bool TunQuicBlockEnabled { get; set; } = true;
        public bool IsStartupEnabled { get; set; }
        public bool IsAutoConnect    { get; set; }
        /// <summary>Auto-connect when the user opens the app by hand (not boot, jump list or
        /// TUN relaunch). Independent of <see cref="IsAutoConnect"/>.</summary>
        public bool IsAutoConnectOnOpen { get; set; }
        /// <summary>Either auto-connect flag needs <see cref="LastAutoConnectServerId"/> kept current.</summary>
        [JsonIgnore]
        public bool WantsAutoConnectTarget => IsAutoConnect || IsAutoConnectOnOpen;
        /// <summary>true = global proxy (default); false = do not take over the system proxy.</summary>
        public bool IsSystemProxyEnabled { get; set; } = true;
        /// <summary>Stable ID (ServerEntry.Id) of the most recently connected server — the target
        /// of both boot and on-open auto-connect.</summary>
        public string? LastAutoConnectServerId { get; set; }
        /// <summary>Legacy (pre-Id) name-based setting. Read once for migration on first load after upgrade.</summary>
        public string? LastAutoConnectServerName { get; set; }
        /// <summary>Stable ID (ServerEntry.Id) of the server selected in the list — restored on next launch
        /// (including the TUN elevated relaunch, which is a brand-new process).</summary>
        public string? LastSelectedServerId { get; set; }
        /// <summary>"" | "quarter" | "half" | "full"; controls Xray log IP masking.</summary>
        public string LogMaskAddress { get; set; } = string.Empty;
        /// <summary>Legacy verbose toggle (true → "info", false → "warning"). SettingsService
        /// migrates this into <see cref="XrayLogLevel"/> on load; not read anywhere else.</summary>
        public bool VerboseXrayLog { get; set; }
        /// <summary>"debug" | "info" | "warning". Null reads as the default, see
        /// <see cref="XrayUI.Services.XrayLogLevel"/>. For a file that predates it,
        /// SettingsService.LoadSettingsAsync fills it from <see cref="VerboseXrayLog"/>.</summary>
        public string? XrayLogLevel { get; set; }
        /// <summary>Enable Xray's per-query DNS resolution log (log.dnsLog).</summary>
        public bool DnsLog { get; set; }

        // ── Internationalization ──────────────────────────────────────────────
        /// <summary>BCP-47 tag from <see cref="XrayUI.Helpers.LanguageHelper.SupportedLanguages"/>, or null to follow system.</summary>
        public string? Language { get; set; }

        // ── Personalization ───────────────────────────────────────────────────
        /// <summary>"Light" | "Dark" | "Default" (follows system)</summary>
        public string? ThemeSetting { get; set; }
        /// <summary>"Mica" | "Acrylic"</summary>
        public string? BackdropSetting { get; set; }
        public string? ColorSs        { get; set; }
        public string? ColorVless     { get; set; }
        public string? ColorVmess     { get; set; }
        public string? ColorHysteria2 { get; set; }
        public string? ColorFallback  { get; set; }
        public bool ShowLatencyInDetails { get; set; } = true;
        public bool ShowAiUnlockInDetails { get; set; } = true;
        public bool ShowGroupInDetails { get; set; } = true;
        public bool OpenServerFilterPanelOnStartup { get; set; }

        // ── Global hotkeys ────────────────────────────────────────────────────
        /// <summary>"mods:vk" — Win32 RegisterHotKey MOD_* flags and virtual-key code, or null if never set.</summary>
        public string? HotkeyToggleCombo { get; set; }
        /// <summary>"mods:vk", or null if never set.</summary>
        public string? HotkeyRestoreCombo { get; set; }
        /// <summary>"mods:vk" for switching smart/global routing, or null if never set.</summary>
        public string? HotkeyRoutingCombo { get; set; }
        /// <summary>"mods:vk" for opening and closing the tray panel, or null if never set.</summary>
        public string? HotkeyTrayPanelCombo { get; set; }

        // ── DNS ───────────────────────────────────────────────────────────────
        /// <summary>Resolver for the region's domestic domains. null = that region's default.</summary>
        public string? DirectDnsServer { get; set; }
        /// <summary>Proxy DNS for foreign domains, resolved through the proxy outbound. null = use the default 8.8.8.8.</summary>
        public string? ProxyDnsServer { get; set; }
        /// <summary>Values from <see cref="XrayUI.Services.DnsQueryStrategy"/>.</summary>
        public string DnsQueryStrategy { get; set; } = "UseIPv4";
        public bool DnsCacheEnabled { get; set; } = true;
        /// <summary>Enable xray FakeDNS. Only takes effect when IsTunMode is true.</summary>
        public bool FakeDnsEnabled { get; set; }

        // ── Custom routing rules ──────────────────────────────────────────────
        /// <summary>User-defined routing rules. Applied only when RoutingMode == "smart".</summary>
        public List<CustomRoutingRule>? CustomRules { get; set; }

        /// <summary>
        /// A complete xray routing object ({ domainStrategy, balancers?, rules }) that replaces the
        /// default template in smart mode. TUN's required rules and <see cref="CustomRules"/> go ahead
        /// of its own, except that while <see cref="TunQuicBlockEnabled"/> is in effect its process
        /// rules precede custom domain and IP rules.
        /// </summary>
        public JsonObject? AdvancedRouting { get; set; }

        /// <summary>
        /// A detached copy, for overriding values without touching SettingsService's cached instance.
        /// Goes through the source-generated JSON, so a field added later can't be missed;
        /// <see cref="IsFailedLoadFallback"/> is deliberately not carried over.
        /// </summary>
        public AppSettings Clone() =>
            JsonSerializer.Deserialize(
                JsonSerializer.Serialize(this, AppJsonSerializerContext.Default.AppSettings),
                AppJsonSerializerContext.Default.AppSettings)
            ?? throw new InvalidOperationException("Could not clone AppSettings.");

        // ── Config profiles ─────────────────────────────────────
        /// <summary>
        /// When set, the next start in that mode uses the hand-written profile from
        /// <c>%LocalAppData%\XrayUI\profiles\</c> instead of the generated config. The profile owns
        /// every section except outbounds, which come from the selected node. The TUN toggle picks the
        /// slot, not the profile's contents, so elevation and route cleanup stay driven by it.
        /// </summary>
        public bool UseTunConfigProfile { get; set; }

        /// <inheritdoc cref="UseTunConfigProfile"/>
        public bool UseProxyConfigProfile { get; set; }

        // ── Subscriptions ─────────────────────────────────────────────────────
        /// <summary>Persisted subscription sources. Nodes derived from these carry SubscriptionId = the entry's Id.</summary>
        public List<SubscriptionEntry>? Subscriptions { get; set; }
    }
}
