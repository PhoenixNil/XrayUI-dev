using System.Text.Json;
using System.Text.Json.Nodes;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.Tests
{
    public class XrayConfigBuilderTests
    {
        [Theory]
        [InlineData("1,2,3", "[1,2,3]")]
        [InlineData("AQID", "[1,2,3]")]
        [InlineData("10, 20,, 30", "[10,20,30]")]
        [InlineData("1,2", null)]
        [InlineData("AAAAAA==", null)]
        public void Wireguard_OnlyIncludesThreeReservedValues(string reserved, string? expected)
        {
            var server = new ServerEntry { Protocol = "wireguard", Host = "::1", Port = 443, WgReserved = reserved };
            var config = JsonNode.Parse(XrayConfigBuilder.Build(server, new AppSettings(), 8000).Json)!;
            var settings = config["outbounds"]![0]!["settings"]!.AsObject();

            Assert.Equal(expected is not null, settings.ContainsKey("reserved"));
            Assert.Equal(expected, settings["reserved"]?.ToJsonString());
            Assert.Equal("[::1]:443", settings["peers"]![0]!["endpoint"]!.GetValue<string>());
        }

        [Fact]
        public void Chain_PreservesBothDialerAndInterfaceAndUsesEntryHost()
        {
            var entry = new ServerEntry { Protocol = "ss", Host = "entry.example.com" };
            var exit = new ServerEntry { Protocol = "socks", Host = "exit.example.com", Username = "user" };
            var chain = new ServerEntry { Protocol = "chain", ChainEntryServerId = entry.Id, ChainExitServerId = exit.Id };
            var settings = new AppSettings { IsTunMode = true, TunOutboundInterface = "Ethernet" };
            var built = XrayConfigBuilder.Build(chain, settings, 8000, [entry, exit]);
            var config = JsonNode.Parse(built.Json)!;
            var proxy = config["outbounds"]![0]!;
            var sockopt = proxy["streamSettings"]!["sockopt"]!;

            Assert.Equal("chain-entry", sockopt["dialerProxy"]!.GetValue<string>());
            Assert.Equal("Ethernet", sockopt["interface"]!.GetValue<string>());
            Assert.Equal("user", proxy["settings"]!["user"]!.GetValue<string>());
            Assert.Equal(entry.Host, built.DialedHost);
            Assert.Equal(settings.LocalMixedPort, built.SystemProxyPort);
        }

        [Fact]
        public void BlockOutbound_BlocksEverythingWithoutHoldingConnections()
        {
            var settings = new AppSettings { IsTunMode = true };
            var config = JsonNode.Parse(XrayConfigBuilder.Build(new ServerEntry { Protocol = "ss" }, settings, 8000).Json)!;
            var block = config["outbounds"]!.AsArray().Single(o => o!["tag"]!.GetValue<string>() == "block")!;

            Assert.Equal("freedom", block["protocol"]!.GetValue<string>());
            Assert.Equal("""{"firewall":[{"action":"block","delay":0}]}""", block["settings"]!.ToJsonString());
        }

        [Fact]
        public void SmartRouting_ClonesAdvancedRulesAndPrependsEnabledCustomRules()
        {
            var settings = new AppSettings
            {
                CustomRules =
                [
                    new() { Type = "ip", Match = "127.0.0.1", OutboundTag = "block" },
                    new() { Type = "unknown", Match = "example.org" },
                    new() { Match = "disabled", IsEnabled = false }
                ],
                AdvancedRouting = JsonNode.Parse("""{"rules":[{"outboundTag":"direct"}]}""")!.AsObject()
            };
            var server = new ServerEntry { Protocol = "ss" };
            var config = JsonNode.Parse(XrayConfigBuilder.Build(server, settings, 8000).Json)!;
            var rules = config["routing"]!["rules"]!.AsArray();

            Assert.Equal(3, rules.Count);
            Assert.Equal("127.0.0.1", rules[0]!["ip"]![0]!.GetValue<string>());
            Assert.Equal("example.org", rules[1]!["domain"]![0]!.GetValue<string>());
            Assert.Equal("direct", rules[2]!["outboundTag"]!.GetValue<string>());
            Assert.Single(settings.AdvancedRouting["rules"]!.AsArray());
            Assert.False(settings.AdvancedRouting.ContainsKey("domainStrategy"));
        }

        private static JsonNode Routing(AppSettings settings)
        {
            var built = XrayConfigBuilder.Build(new ServerEntry { Protocol = "ss" }, settings, 8000);
            return JsonNode.Parse(built.Json)!["routing"]!;
        }

        /// <summary>Every generated rule as "first condition's first value > outbound".</summary>
        private static string[] Rules(AppSettings settings) =>
            Routing(settings)["rules"]!.AsArray().Select(rule =>
            {
                var condition = rule!["domain"] ?? rule["ip"] ?? rule["process"] ?? rule["port"] ?? rule["network"];
                var value = condition is JsonArray values ? values[0] : condition;
                return $"{value} > {rule["outboundTag"]}";
            }).ToArray();

        private static string[] TunRules(AppSettings settings)
        {
            settings.IsTunMode = true;
            return Rules(settings);
        }

        private static AppSettings MixedRules(bool blockQuic) => new()
        {
            TunQuicBlockEnabled = blockQuic,
            CustomRules =
            [
                new() { Type = "domain", Match = "custom.example", OutboundTag = "proxy" },
                new() { Type = "process", Match = "custom.exe", OutboundTag = "direct" },
            ],
            AdvancedRouting = JsonNode.Parse("""
                {"rules":[
                    {"domain":["advanced.example"],"outboundTag":"proxy"},
                    {"process":["advanced.exe"],"outboundTag":"direct"}
                ]}
                """)!.AsObject()
        };

        [Fact]
        public void TunQuicBlock_LetsOnlyProcessRulesPrecedeIt()
        {
            Assert.Equal(
            [
                "self/ > direct",
                "custom.exe > direct",
                "advanced.exe > direct",
                "443 > block",
                "custom.example > proxy",
                "advanced.example > proxy",
            ], TunRules(MixedRules(blockQuic: true)));
        }

        [Fact]
        public void TunQuicBlock_SwitchedOffKeepsTheListedOrder()
        {
            Assert.Equal(
            [
                "self/ > direct",
                "custom.example > proxy",
                "custom.exe > direct",
                "advanced.example > proxy",
                "advanced.exe > direct",
            ], TunRules(MixedRules(blockQuic: false)));
        }

        [Fact]
        public void TunQuicBlock_AppliesToGlobalRoutingToo()
        {
            var settings = new AppSettings { RoutingMode = "global" };
            Assert.Equal(["self/ > direct", "443 > block", "tcp,udp > proxy"], TunRules(settings));

            settings.TunQuicBlockEnabled = false;
            Assert.Equal(["self/ > direct", "tcp,udp > proxy"], TunRules(settings));
        }

        [Fact]
        public void TunQuicBlock_StaysOnForSettingsSavedBeforeItHadASwitch()
        {
            var settings = JsonSerializer.Deserialize(
                """{"IsTunMode":true}""", AppJsonSerializerContext.Default.AppSettings)!;

            Assert.Contains("443 > block", TunRules(settings));
        }

        [Theory]
        [InlineData("AsIs", true)]
        [InlineData("IPOnDemand", true)]
        [InlineData("IPIfNonMatch", false)]
        public void DomainStrategy_OnlyIPIfNonMatchGoesWithoutTheBuiltInCatchAll(string strategy, bool hasCatchAll)
        {
            var settings = new AppSettings { RoutingDomainStrategy = strategy };
            string[] catchAll = hasCatchAll ? ["tcp,udp > proxy"] : [];
            string[] builtIn = ["geosite:google > proxy", "geosite:cn > direct", "geoip:cn > direct", .. catchAll];

            Assert.Equal(strategy, Routing(settings)["domainStrategy"]!.GetValue<string>());
            Assert.Equal(builtIn, Rules(settings));
            Assert.Equal(["self/ > direct", "443 > block", .. builtIn], TunRules(settings));
        }

        [Theory]
        [InlineData("""{"type":"field","outboundTag":"proxy","network":"tcp,udp"}""", false)]
        [InlineData("""{"type":"field","outboundTag":"proxy","network":"tcp, udp"}""", false)]
        [InlineData("""{"type":"field","outboundTag":"proxy","network":"TCP,UDP"}""", false)]
        [InlineData("""{"ruleTag":"rest","network":["udp","tcp"],"outboundTag":"proxy"}""", false)]
        [InlineData("""{"network":[" TCP "," UDP "],"outboundTag":"proxy"}""", false)]
        [InlineData("""{"network":"tcp,udp","domain":[],"outboundTag":"proxy"}""", false)]
        [InlineData("""{"network":"tcp,udp,icmp","outboundTag":"proxy"}""", true)]
        [InlineData("""{"network":"tcp,udp","outboundTag":"direct"}""", true)]
        [InlineData("""{"network":"tcp,udp","balancerTag":"proxy"}""", true)]
        [InlineData("""{"network":"tcp,udp","port":"443","outboundTag":"proxy"}""", true)]
        [InlineData("""{"network":"udp","outboundTag":"proxy"}""", true)]
        public void DomainStrategy_IPIfNonMatchDropsAnAdvancedCatchAllOnlyIfItTargetsTheProxy(string closing, bool kept)
        {
            var advanced = JsonNode.Parse(
                $$"""{"domainStrategy":"ipifnonmatch","rules":[{"ip":["1.1.1.1"],"outboundTag":"direct"},{{closing}}]}""")!;
            var settings = new AppSettings { AdvancedRouting = advanced.DeepClone().AsObject() };

            Assert.Equal(kept ? 2 : 1, Rules(settings).Length);
            Assert.True(JsonNode.DeepEquals(advanced, settings.AdvancedRouting));
        }

        [Theory]
        [InlineData("ipifnonmatch", "IPIfNonMatch")]
        [InlineData("IPONDEMAND", "IPOnDemand")]
        [InlineData("bogus", "AsIs")]
        [InlineData("", "AsIs")]
        public void BuildDefaultRoutingTemplate_NormalizesDomainStrategy(string raw, string expected)
        {
            var settings = new AppSettings { RoutingDomainStrategy = raw };

            var template = XrayConfigBuilder.BuildDefaultRoutingTemplate(settings);

            Assert.Equal(expected, template["domainStrategy"]!.GetValue<string>());
            Assert.Equal(expected, Routing(settings)["domainStrategy"]!.GetValue<string>());
        }

        [Fact]
        public void DomainStrategy_OfTheBuiltInRulesReachesNeitherAdvancedNorGlobalRouting()
        {
            var settings = new AppSettings
            {
                RoutingDomainStrategy = "IPIfNonMatch",
                AdvancedRouting = JsonNode.Parse("""{"rules":[{"network":"tcp,udp","outboundTag":"proxy"}]}""")!.AsObject()
            };
            Assert.Equal("AsIs", Routing(settings)["domainStrategy"]!.GetValue<string>());
            Assert.Equal(["tcp,udp > proxy"], Rules(settings));

            settings.RoutingMode = "global";
            Assert.Equal("AsIs", Routing(settings)["domainStrategy"]!.GetValue<string>());
            Assert.Equal(["tcp,udp > proxy"], Rules(settings));
        }
    }
}
