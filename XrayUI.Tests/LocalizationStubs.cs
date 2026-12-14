namespace XrayUI.Helpers
{
    // Test-side stand-ins for the WinAppSDK ResourceLoader-backed localization
    // facade (Helpers/L.cs, Helpers/Loc.cs). Only the members that linked
    // production sources actually touch are stubbed; add members here when a
    // newly linked file references more of L.*.
    public static partial class L
    {
        public static string Chain_NeedServerList => "Missing server list";
        public static string Chain_EndpointMissing => "Missing endpoint";
        public static string ChainProxy_EntryExitSame => "Same endpoint";
        public static string Chain_NoNesting => "Nested chain";
        public static string ServerDetail_Timeout => "Timeout";
        public static string Subscription_DialogTitle_Add => "Add";
        public static string Subscription_DialogTitle_Manage => "Manage";
        public static string Subscription_UpdateAll => "Refresh all";
        public static string Subscription_NeverUpdated => "Never updated";
        public static string Subscription_JustNow => "Just now";
    }

    public static class Loc
    {
        public static string Format(string key, params object?[] args) =>
            $"{key}({string.Join(",", args)})";
    }
}
