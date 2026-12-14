using System.Collections.ObjectModel;
using XrayUI.Models;

namespace Microsoft.UI.Xaml
{
    public enum Visibility { Visible, Collapsed }
    public readonly record struct Thickness(double Left, double Top, double Right, double Bottom);
}

namespace Microsoft.UI.Dispatching
{
    public delegate void DispatcherQueueHandler();

    // Each test panel gets its own queue. Drain it after a batch of server mutations.
    public sealed class DispatcherQueue
    {
        private readonly Queue<DispatcherQueueHandler> _pending = new();
        public static DispatcherQueue GetForCurrentThread() => new();
        public void TryEnqueue(DispatcherQueueHandler action) => _pending.Enqueue(action);

        public void Drain()
        {
            while (_pending.TryDequeue(out var action)) action();
        }
    }
}

namespace XrayUI.ViewModels
{
    public sealed partial class TrayPanelViewModel
    {
        internal void DrainDispatcher() => _dispatcher.Drain();
    }

    public sealed class MainViewModel : ObservableObject
    {
        public ServerListViewModel ServerList { get; } = new();
        public ControlPanelViewModel ControlPanel { get; } = new();
        public ServerEntry? DisplayedServer => ServerList.SelectedServer;
        public string ActiveServerName => DisplayedServer?.Name ?? string.Empty;
        public bool TrayShowsRunning => false;
        public IReadOnlyList<string> RecentServerIds { get; set; } = [];
    }

    public sealed partial class ServerListViewModel
    {
        public ObservableCollection<ServerEntry> Servers { get; } = new();
        public bool CanRunServer(ServerEntry server) => !server.IsChain;
        public void RevealServer(ServerEntry server) => SelectedServer = server;
    }

    public sealed class ControlPanelViewModel : ObservableObject
    {
        public bool IsRunning => false;
        public bool IsReapplying => false;
        public bool CanStartStop => false;
        public bool IsCustomConfigActive => false;
        public bool IsBuiltInConfigEnabled => true;
        public bool IsSystemProxyEnabled => false;
        public bool IsModeToggleEnabled => false;
        public bool IsTunMode { get; set; }
        public bool IsTunToggleEnabled => false;
        public string RoutingMode => "smart";
        public IAsyncRelayCommand StartStopCommand => throw new NotSupportedException();
        public IAsyncRelayCommand SetProxyModeCommand => throw new NotSupportedException();
        public IAsyncRelayCommand SetRoutingModeCommand => throw new NotSupportedException();
        public Task SwitchToSelectedServerAsync() => throw new NotSupportedException();
    }
}

namespace XrayUI.Helpers
{
    public static partial class L
    {
        public static string TrayPanel_NodeUnavailable => "Unavailable";
        public static string TrayPanel_Connected => "Connected";
        public static string ControlPanel_StatusApplying => "Applying";
        public static string Main_NotConnected => "Not connected";
    }
}
