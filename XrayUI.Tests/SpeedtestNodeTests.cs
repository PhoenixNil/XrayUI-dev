using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.Tests
{
    public class SpeedtestNodeTests
    {
        [Fact]
        public void Capture_KeepsOriginalResultTargetAndDetachesOutbound()
        {
            var row = new ServerEntry { Host = "original.example", Port = 443, Protocol = "vless" };
            var node = SpeedtestNode.Capture(row, row, null) with { Port = 12345 };
            row.Host = "edited.example";
            row.Port = 8443;

            Assert.Same(row, node.Server);
            Assert.Null(node.ChainEntry);
            Assert.Equal("original.example", node.Exit.Host);
            Assert.Equal(443, node.Exit.Port);
            Assert.Equal(12345, node.Port);
        }

        [Fact]
        public void Capture_ChainKeepsBothHopsAcrossSubscriptionRefresh()
        {
            var entry = new ServerEntry { Protocol = "trojan", Password = "original" };
            var exit = new ServerEntry { Protocol = "vless", Sni = "original.example" };
            var chain = new ServerEntry { Protocol = "chain", ChainEntryServerId = entry.Id, ChainExitServerId = exit.Id };
            var node = SpeedtestNode.Capture(chain, exit, entry);

            entry.CopyConfigFrom(new ServerEntry { Password = "changed" });
            exit.CopyConfigFrom(new ServerEntry { Sni = "changed.example" });

            Assert.Same(chain, node.Server);
            Assert.Equal("original", node.ChainEntry!.Password);
            Assert.Equal("original.example", node.Exit.Sni);
        }
    }
}
