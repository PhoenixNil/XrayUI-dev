using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Models;

namespace XrayUI.Services
{
    public interface IDialogService
    {
        Task<string?> ShowImportLinkDialogAsync();
        Task<SubscriptionEntry?> ShowSubscriptionsDialogAsync(ManageSubscriptionsViewModel vm);
        Task<ServerEntry?> ShowEditServerDialogAsync(ServerEntry? existing);
        Task<ServerEntry?> ShowChainProxyDialogAsync(IEnumerable<ServerEntry> servers, ServerEntry? existing = null);
        Task<(int port, bool allowLan)?> ShowEditPortDialogAsync(int currentPort, bool currentAllowLan);
        Task ShowErrorAsync(string title, string message, XamlRoot? xamlRoot = null);
        /// <param name="xamlRoot">Override which window the dialog is rooted in. Null = MainWindow.
        /// A secondary window must pass its own root, or the dialog renders behind it.</param>
        Task<bool> ShowConfirmationAsync(string title, string message, string? confirmText = null, string? cancelText = null, bool isDanger = false, XamlRoot? xamlRoot = null);
        /// <summary>On confirm, writes the chosen TUN options into <paramref name="settings"/> and
        /// returns true; the caller persists them.</summary>
        Task<bool> ShowTunConfirmationDialogAsync(AppSettings settings);
        Task ShowShareLinkDialogAsync(string serverName, string link);

        /// <param name="notes">Release notes for the dialog body; empty leaves just the title and
        /// buttons.</param>
        Task<bool> ShowUpdateConfirmDialogAsync(
            Version newVersion, IReadOnlyList<string> notes);

        /// <summary>A null progress percent makes the bar indeterminate.</summary>
        Task ShowProgressBarDialogAsync(string title, Func<IProgress<ProgressDialogUpdate>, CancellationToken, Task> work, XamlRoot? xamlRoot = null);

        /// <summary>On save, writes into <paramref name="settings"/> and returns true.</summary>
        /// <param name="isTunMode">The live toggle, not <c>settings.IsTunMode</c>, which lags it until
        /// the next connect. FakeDNS is only offered in TUN mode.</param>
        Task<bool> ShowDnsSettingsDialogAsync(AppSettings settings, bool isTunMode);

        /// <summary>
        /// Null when cancelled; <c>cleared</c> when the user removed the hotkey, otherwise the captured
        /// combo. The dialog only captures: the caller registers the combo with user32 and persists it
        /// only if that succeeds.
        /// </summary>
        Task<(bool cleared, uint mods, uint vk)?> ShowHotkeyRecorderDialogAsync(string title, uint currentMods, uint currentVk);
    }
}
