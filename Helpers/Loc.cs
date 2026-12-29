using Microsoft.Windows.ApplicationModel.Resources;

namespace XrayUI.Helpers;

/// <summary>
/// Wraps WinAppSDK's <see cref="ResourceLoader"/> over <c>Strings/{lang}/Resources.resw</c>. The
/// loader is frozen at the locale active when this class is first touched, so changing the
/// language takes a process restart.
/// </summary>
public static class Loc
{
    private static readonly ResourceLoader _loader = new();

    public static string GetString(string key) => _loader.GetString(key);

    public static string Format(string key, params object?[] args) =>
        string.Format(_loader.GetString(key), args);
}
