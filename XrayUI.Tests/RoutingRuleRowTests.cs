using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.Tests;

public class RoutingRuleRowTests
{
    private static string[] Describe(JsonObject routing) =>
        RoutingRuleRow.FromRouting(routing).Select(row => $"{Badge(row)} | {row.Summary} | {row.Target}").ToArray();

    private static string[] Describe(string json) => Describe(JsonNode.Parse(json)!.AsObject());

    // Single also proves that exactly one badge shows.
    private static string Badge(RoutingRuleRow row) => new[]
    {
        ("domain", row.DomainVisibility),
        ("ip", row.IpVisibility),
        ("process", row.ProcessVisibility),
        ("other", row.OtherVisibility),
    }.Single(badge => badge.Item2 == Visibility.Visible).Item1;

    [Theory]
    [InlineData("cn", "geosite:cn", "geoip:cn")]
    [InlineData("ru", "geosite:category-ru", "geoip:ru")]
    [InlineData("ir", "geosite:category-ir", "geoip:ir")]
    public void BuiltInTemplate_ListsTheRegionsRulesInMatchOrder(string region, string geosite, string geoip)
    {
        var template = XrayConfigBuilder.BuildDefaultRoutingTemplate(new AppSettings { RoutingRegion = region });

        Assert.Equal(
        [
            "domain | geosite:google | proxy",
            $"domain | {geosite} · geosite:private | direct",
            $"ip | {geoip} · geoip:private | direct",
            "other | All other traffic | proxy",
        ], Describe(template));
    }

    [Fact]
    public void AdvancedRules_KeepEveryConditionAndTheBalancer()
    {
        Assert.Equal(
        [
            "domain | geosite:netflix · network: udp · port: 443 | us-balancer",
            "process | steam.exe · epic.exe | direct",
            "other | inboundTag: api-in · futureKey: {\"a\":1,\"b\":2} | api",
            "ip | 1.1.1.1 · domain: a.com, b.com | block",
            "other | All other traffic | direct",
        ], Describe("""
            {"rules":[
                {"type":"field","ruleTag":"n","network":"udp","port":443,"domain":["geosite:netflix"],"balancerTag":"us-balancer"},
                {"process":"steam.exe, , epic.exe,","outboundTag":"direct"},
                {"inboundTag":["api-in"],"futureKey":{"a":1,"b":2},"user":null,"outboundTag":"api"},
                {"ip":["1.1.1.1"],"domain":["a.com","b.com"],"outboundTag":"block"},
                {"network":"tcp, udp","outboundTag":"direct"}
            ]}
            """));
    }

    [Fact]
    public void EmptyPrimaryCondition_DoesNotClaimTheRowBadge()
    {
        Assert.Equal(
        [
            "ip | 1.1.1.1 | direct",
            "other | All other traffic | proxy",
        ], Describe("""{"rules":[{"domain":[],"ip":["1.1.1.1"],"outboundTag":"direct"}]}"""));
    }

    [Fact]
    public void RuleWithoutConditions_HasNullDetailsInsteadOfEmptyTooltip()
    {
        var row = RoutingRuleRow.FromRouting(
            JsonNode.Parse("""{"rules":[{"outboundTag":"direct"}]}""")!.AsObject())[0];

        Assert.Equal(string.Empty, row.Summary);
        Assert.Null(row.Details);
        Assert.Equal("direct", row.Target);
    }

    [Theory]
    [InlineData("""{"domainStrategy":"AsIs"}""")]
    [InlineData("""{"rules":{}}""")]
    [InlineData("""{"rules":["not a rule", null]}""")]
    public void NoUsableRules_LeavesTheDefaultOutbound(string json)
    {
        Assert.Equal(["other | All other traffic | proxy"], Describe(json));
    }

    [Theory]
    [InlineData("""{"rules":[{"ip":["1.1.1.1"],"ip":["8.8.8.8"],"outboundTag":"direct"}]}""")]
    [InlineData("""{"rules":[],"rules":[]}""")]
    public void RepeatedKey_ShowsTheJsonInsteadOfThrowing(string json)
    {
        Assert.Equal([$"other | {json} | "], Describe(json));
    }

    [Fact]
    public void Details_PutsEachValueOnItsOwnLine()
    {
        var row = RoutingRuleRow.FromRouting(
            JsonNode.Parse("""{"rules":[{"domain":["a.com","b.com"],"port":"80,443"}]}""")!.AsObject())[0];

        Assert.Equal(string.Join(Environment.NewLine, "a.com", "b.com", "port: 80, 443"), row.Details);
    }
}
