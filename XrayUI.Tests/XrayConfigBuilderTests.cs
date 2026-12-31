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
    }
}
