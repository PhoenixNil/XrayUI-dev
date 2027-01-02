using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using XrayUI.Helpers;
using XrayUI.Services;

namespace XrayUI.Models
{
    /// <summary>One rule of an xray routing object, as a read-only row in the rules window.</summary>
    public sealed class RoutingRuleRow
    {
        // "domain" | "ip" | "process", or null for a rule with none of them.
        private readonly string? _type;

        private RoutingRuleRow(string? type, List<string> conditions, string target)
        {
            _type = type;
            Summary = string.Join(" · ", conditions);
            Details = conditions.Count > 0 ? string.Join(Environment.NewLine, conditions) : null;
            Target = target;
        }

        public string Summary { get; }

        /// <summary>The same as <see cref="Summary"/>, one value per line, for the row tooltip. Null
        /// when the rule has no conditions, so hovering doesn't open an empty tooltip.</summary>
        public string? Details { get; }

        /// <summary>An outbound tag, or a balancer's.</summary>
        public string Target { get; }

        // Helpers for x:Bind (OneTime) inside DataTemplate, as on CustomRoutingRule.
        public Visibility DomainVisibility  => VisibleFor("domain");
        public Visibility IpVisibility      => VisibleFor("ip");
        public Visibility ProcessVisibility => VisibleFor("process");
        public Visibility OtherVisibility   => VisibleFor(null);

        private Visibility VisibleFor(string? type) => _type == type ? Visibility.Visible : Visibility.Collapsed;

        public static List<RoutingRuleRow> ForGlobalMode() =>
            [new(null, [L.CustomRules_AllTraffic], XrayConfigConstants.ProxyOutboundTag)];

        /// <summary>
        /// The rules of <paramref name="routing"/> in match order. Closed by a catch-all row even if
        /// the JSON has none: xray sends unmatched traffic to the first outbound, which is the proxy.
        /// </summary>
        public static List<RoutingRuleRow> FromRouting(JsonObject routing)
        {
            List<RoutingRuleRow> rows = [];
            var hasCatchAll = false;

            try
            {
                foreach (var rule in (routing["rules"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    var (type, conditions) = ReadConditions(rule);
                    var isCatchAll = XrayConfigBuilder.IsCatchAllRule(rule);
                    hasCatchAll |= isCatchAll;

                    rows.Add(new RoutingRuleRow(
                        type,
                        isCatchAll ? [L.CustomRules_RemainingTraffic] : conditions,
                        XrayConfigBuilder.AsText(rule["outboundTag"] ?? rule["balancerTag"])));
                }
            }
            catch (ArgumentException)
            {
                // AdvancedRouting is hand-written, and a repeated key only surfaces on first access.
                return [new RoutingRuleRow(null, [routing.ToJsonString()], string.Empty)];
            }

            if (!hasCatchAll)
            {
                rows.Add(new RoutingRuleRow(
                    null, [L.CustomRules_RemainingTraffic], XrayConfigConstants.ProxyOutboundTag));
            }

            return rows;
        }

        /// <summary>
        /// The values of the first domain, ip or process condition, then every other condition as
        /// "key: values". Keys this app doesn't know are kept, so a row never looks broader than its
        /// rule.
        /// </summary>
        private static (string? Type, List<string> Conditions) ReadConditions(JsonObject rule)
        {
            string? type = null;
            List<string> conditions = [];

            foreach (var (key, values) in XrayConfigBuilder.RuleConditions(rule))
            {
                if (type is null && key is "domain" or "ip" or "process")
                {
                    type = key;
                    conditions.InsertRange(0, values);
                }
                else
                {
                    conditions.Add($"{key}: {string.Join(", ", values)}");
                }
            }

            return (type, conditions);
        }
    }
}
