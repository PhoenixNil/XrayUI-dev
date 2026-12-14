using System.Text.Json;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.Tests
{
    public class ModelPersistenceTests
    {
        [Fact]
        public void ServerEntry_LegacyJsonKeepsDefaultsAndExcludesRuntimeState()
        {
            var typeInfo = AppJsonSerializerContext.Default.ServerEntry;
            var server = JsonSerializer.Deserialize("""{"Id":" ","Name":"旧节点"}""", typeInfo)!;

            Assert.True(Guid.TryParseExact(server.Id, "N", out _));
            Assert.Equal("旧节点", server.Name);
            Assert.Equal("tcp", server.Network);
            var fields = typeInfo.Properties.Where(p => p.PropertyType == typeof(string) && p.Set is not null);
            Assert.Contains(fields, p => p.Name == nameof(ServerEntry.WgReserved));
            foreach (var field in fields)
            {
                if (field.Name is nameof(ServerEntry.Id) or nameof(ServerEntry.Name) or nameof(ServerEntry.Network))
                    continue;
                Assert.Equal((field.Name, string.Empty), (field.Name, field.Get!(server)));
            }

            server.IsActive = true;
            server.IsTestingLatency = true;
            server.LatencyMs = 42;
            server.IsFavorite = true;
            var json = JsonSerializer.Serialize(server, AppJsonSerializerContext.Readable<ServerEntry>());
            Assert.Contains("旧节点", json);
            var restored = JsonSerializer.Deserialize(json, typeInfo)!;
            Assert.Equal(server.Id, restored.Id);
            Assert.True(restored.IsFavorite);
            Assert.False(restored.IsActive);
            Assert.False(restored.IsTestingLatency);
            Assert.Null(restored.LatencyMs);
        }

        [Fact]
        public void SubscriptionUsage_RoundTripsIndividualFieldsAndNotifiesOncePerChange()
        {
            var sub = new SubscriptionEntry();
            List<string?> changes = [];
            sub.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
            var usage = new SubscriptionUserInfo(10, 20, 100, DateTimeOffset.UnixEpoch);
            sub.Usage = usage;
            sub.Usage = usage;
            Assert.Equal([
                nameof(sub.Upload), nameof(sub.Download), nameof(sub.Total), nameof(sub.Expire),
                nameof(sub.HasTraffic), nameof(sub.TrafficText), nameof(sub.HasExpiry),
                nameof(sub.ExpiryText), nameof(sub.TrafficLineText)
            ], changes);

            sub.Download = 30;
            var typeInfo = AppJsonSerializerContext.Default.SubscriptionEntry;
            var json = JsonSerializer.Serialize(sub, typeInfo);
            Assert.DoesNotContain("\"Usage\"", json);
            var restored = JsonSerializer.Deserialize(json, typeInfo)!;
            Assert.Equal(usage with { Down = 30 }, restored.Usage);
            Assert.True(restored.HasTraffic);
            Assert.True(restored.HasExpiry);
        }

        [Fact]
        public void SettingsClone_MigratesLegacyMatchAndDetachesMutableLists()
        {
            var settings = JsonSerializer.Deserialize(
                """{"CustomRules":[{"Type":"ip","Match":"127.0.0.1\n::1"}]}""",
                AppJsonSerializerContext.Default.AppSettings)!;
            var original = Assert.Single(settings.CustomRules!);
            var copy = Assert.Single(settings.Clone().CustomRules!);
            Assert.Equal(["127.0.0.1", "::1"], copy.Ip);
            Assert.Null(copy.Domain);
            Assert.Null(copy.Process);
            copy.Ip!.Clear();
            Assert.Equal(["127.0.0.1", "::1"], original.Ip);
        }
    }
}
