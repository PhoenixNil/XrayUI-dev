using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    /// <summary>
    /// The panel a left click on the tray icon opens: connection state, routing mode and the two
    /// proxy switches, reachable without bringing the main window back, plus a node list it can
    /// drill into to switch nodes.
    ///
    /// The panel is rebuilt on every open and this VM is disposed when it closes. All of its
    /// bindings go through this object instead of straight onto ControlPanelViewModel, so every
    /// subscription into the long-lived view models is owned here and dropped in
    /// <see cref="Dispose"/>. Bound directly, x:Bind's change trackers would stay subscribed to
    /// them after each panel closed, until a later change found the panel collected. The view
    /// separately tracks latency for its realized rows only.
    /// </summary>
    public sealed partial class TrayPanelViewModel : ObservableObject, IDisposable
    {
        // Up to this many nodes the list shows them all. Past it the list stops at five and a half
        // rows, the half row showing there is more to scroll to, and the header offers a search.
        private const int MaxUnscrolledNodeRows = 5;

        private readonly MainViewModel _main;
        private readonly Action _openMainWindow;
        private readonly Action _exitApplication;
        private readonly DispatcherQueue _dispatcher;
        // Captured once: unsubscribed from the same collection in Dispose.
        private readonly ObservableCollection<ServerEntry> _servers;

        // The node the panel describes (MainViewModel.DisplayedServer), watched for a rename or a
        // protocol change.
        private ServerEntry? _server;
        private List<TrayNodeItem> _allPickerItems = [];
        private string _nodeSearchQuery = string.Empty;
        private bool _refreshQueued;
        private bool _disposed;

        /// <param name="openMainWindow">Brings the main window back the way a double-click does.</param>
        /// <param name="exitApplication">Quits the app, as the tray menu's exit item does.</param>
        public TrayPanelViewModel(MainViewModel main, Action openMainWindow, Action exitApplication)
        {
            _main            = main;
            _openMainWindow  = openMainWindow;
            _exitApplication = exitApplication;
            _dispatcher      = DispatcherQueue.GetForCurrentThread();
            _servers         = main.ServerList.Servers;

            _main.PropertyChanged += OnMainPropertyChanged;
            Panel.PropertyChanged += OnPanelPropertyChanged;
            _servers.CollectionChanged += OnServersCollectionChanged;
            TrackServer();
        }

        private ControlPanelViewModel Panel => _main.ControlPanel;

        // ── Header ────────────────────────────────────────────────────────────

        /// <summary>Picks the green app icon, on the same terms as the tray icon: a node switch
        /// (IsReapplying) keeps it green rather than flashing it blue.</summary>
        public bool ShowsRunning => _main.TrayShowsRunning;

        public bool IsConnected => Panel.IsRunning;

        private bool CanToggleConnection() => Panel.CanStartStop;

        [RelayCommand(CanExecute = nameof(CanToggleConnection))]
        private Task ToggleConnectionAsync() => Panel.StartStopCommand.ExecuteAsync(null);

        [RelayCommand]
        private void OpenMainWindow() => _openMainWindow();

        [RelayCommand]
        private void ExitApplication() => _exitApplication();

        // ── Node and status ───────────────────────────────────────────────────

        public string ServerName => _main.ActiveServerName;

        public string ProtocolText => _server?.DisplayProtocol ?? string.Empty;

        // The code, coloured in the view by ProtocolToBrushConverter as in the server list.
        public string? Protocol => _server?.Protocol;

        // With no node selected there is no protocol to caption the name with, so a plain
        // label takes its place and the row keeps its shape.
        public Visibility ProtocolVisibility => _server is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility NodeLabelVisibility => _server is null ? Visibility.Visible : Visibility.Collapsed;

        public string StatusText =>
            Panel.IsReapplying ? L.ControlPanel_StatusApplying :
            Panel.IsRunning    ? L.TrayPanel_Connected :
                                 L.Main_NotConnected;

        public bool IsBusy => Panel.IsReapplying;

        public Visibility ConnectedDotVisibility =>
            Panel.IsRunning && !Panel.IsReapplying ? Visibility.Visible : Visibility.Collapsed;

        public Visibility IdleDotVisibility =>
            !Panel.IsRunning && !Panel.IsReapplying ? Visibility.Visible : Visibility.Collapsed;

        // ── Node list ─────────────────────────────────────────────────────────

        [ObservableProperty]
        public partial bool IsNodePickerOpen { get; private set; }

        // Shown whenever there is a node to pick, including mid-switch, when it only greys out.
        public Visibility NodeChevronVisibility => _servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Not during a connect, stop or switch: a pick would only queue behind it.
        private bool CanOpenNodePicker() => _servers.Count > 0 && !Panel.IsReapplying;

        /// <summary>Based on the full server count so filtering never resizes the panel.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SearchButtonVisibility))]
        public partial double PickerVisibleRows { get; private set; }

        // Only a list long enough to scroll offers the search.
        private bool CanSearchNodes => PickerVisibleRows > MaxUnscrolledNodeRows;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SearchButtonVisibility))]
        public partial bool IsNodeSearchOpen { get; private set; }

        public Visibility SearchButtonVisibility =>
            CanSearchNodes && !IsNodeSearchOpen ? Visibility.Visible : Visibility.Collapsed;

        public string NodeSearchQuery
        {
            get => _nodeSearchQuery;
            set
            {
                if (SetProperty(ref _nodeSearchQuery, value ?? string.Empty) && IsNodePickerOpen)
                    FilterPickerItems();
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(PickerSelectedItem), nameof(EmptyPickerVisibility))]
        public partial IReadOnlyList<TrayNodeItem> PickerItems { get; private set; } = [];

        // The displayed node ranks first whenever it survives the filter.
        public TrayNodeItem? PickerSelectedItem =>
            PickerItems.Count > 0 && ReferenceEquals(PickerItems[0].Server, _server) ? PickerItems[0] : null;

        public Visibility EmptyPickerVisibility => PickerItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        [RelayCommand(CanExecute = nameof(CanOpenNodePicker))]
        private void OpenNodePicker()
        {
            if (IsNodePickerOpen || !CanOpenNodePicker()) return;

            RebuildPickerItems();
            IsNodePickerOpen = true;
        }

        [RelayCommand]
        private void CloseNodePicker()
        {
            IsNodePickerOpen = false;
            CloseNodeSearch();
            _allPickerItems = [];
            PickerItems = _allPickerItems;
        }

        [RelayCommand]
        private void OpenNodeSearch() => StartNodeSearch(string.Empty);

        /// <summary>Opens the search, or carries on in an open one, with <paramref name="text"/>
        /// typed into it, as typing at the list does. False when this list has no search to open.</summary>
        public bool StartNodeSearch(string text)
        {
            // An active search survives a subscription shrinking below the threshold.
            if (!IsNodePickerOpen || (!IsNodeSearchOpen && !CanSearchNodes)) return false;
            // The query is empty whenever the search is closed, so appending also starts one.
            NodeSearchQuery += text;
            IsNodeSearchOpen = true;
            return true;
        }

        /// <summary>Clears and closes the search: the title and the whole list come back.</summary>
        public void CloseNodeSearch()
        {
            if (!IsNodeSearchOpen) return;
            NodeSearchQuery = string.Empty;
            IsNodeSearchOpen = false;
        }

        /// <summary>
        /// Back to the overview, which shows the outcome. Connected, a different node switches the
        /// live session over to it; the panel then shows the switch in progress, and a failure
        /// brings the main window back for its error dialog. Disconnected, it only becomes the
        /// selection, leaving connecting, or turning TUN on first, to the user.
        /// </summary>
        /// <remarks>The view calls this after the list has finished raising its click, so the pick
        /// can run before the overview returns: it comes back already showing the result, and the
        /// window refits around that rather than around the node it replaced.</remarks>
        public void SelectNode(TrayNodeItem item)
        {
            if (!IsNodePickerOpen || _disposed) return;
            if (item.CanRun && !Panel.IsReapplying)
                PickNode(item.Server);
            CloseNodePicker();
        }

        private void PickNode(ServerEntry server)
        {
            // The list is a snapshot; a refresh may have dropped the node since it was built. The
            // node already shown (live, or selected) needs nothing done.
            if (!_servers.Contains(server) || ReferenceEquals(server, _main.DisplayedServer)) return;

            // RevealServer rather than setting SelectedServer: it also clears the main list's
            // search and group filter, which would otherwise hide the node and drop the selection.
            // Connected, the session then moves to the new selection the way the main list's own
            // switch does, following it through a subscription refresh.
            _main.ServerList.RevealServer(server);
            if (Panel.IsRunning)
                _ = Panel.SwitchToSelectedServerAsync();
        }

        /// <summary>Enter in the search box: the first match that can be picked.</summary>
        public void SelectFirstMatch()
        {
            var first = PickerItems.FirstOrDefault(item => item.CanRun);
            if (first is not null) SelectNode(first);
        }

        private void RebuildPickerItems()
        {
            // Rank nodes and resolve chain availability once per refresh, outside the typing path.
            var running = Panel.IsRunning;
            var ordered = TrayNodePickerOrder.Order(_servers, _server, _main.RecentServerIds);
            _allPickerItems = ordered.Select(server => new TrayNodeItem(
                server,
                isRunning: running && ReferenceEquals(server, _server),
                canRun: _main.ServerList.CanRunServer(server))).ToList();
            FilterPickerItems();
            PickerVisibleRows = Math.Min(_servers.Count, MaxUnscrolledNodeRows + 0.5);
        }

        private void FilterPickerItems()
        {
            var query = NodeSearchQuery.Trim();
            PickerItems = query.Length == 0
                ? _allPickerItems
                : _allPickerItems.FindAll(item => item.Server.MatchesNameSearch(query));
        }

        // Coalesced: one refresh for any burst of changes, after the burst. A subscription refresh
        // adds and removes nodes one by one.
        private void QueueRefresh()
        {
            if (_refreshQueued) return;
            _refreshQueued = true;
            Defer(() =>
            {
                _refreshQueued = false;
                if (_disposed) return;
                OnPropertyChanged(nameof(NodeChevronVisibility));
                OpenNodePickerCommand.NotifyCanExecuteChanged();
                if (!IsNodePickerOpen) return;
                if (_servers.Count == 0) CloseNodePicker();
                else RebuildPickerItems();
            });
        }

        // ── Routing ───────────────────────────────────────────────────────────

        // Both false while a config profile owns routing, so neither built-in mode reads as the
        // one in effect.
        public bool IsSmartRouting => !Panel.IsCustomConfigActive && Panel.RoutingMode != "global";

        public bool IsGlobalRouting => !Panel.IsCustomConfigActive && Panel.RoutingMode == "global";

        public bool CanChangeRouting => Panel.IsBuiltInConfigEnabled;

        [RelayCommand]
        private void SelectRouting(string mode)
        {
            if (mode == Panel.RoutingMode || !CanChangeRouting)
            {
                // A ToggleButton unchecks itself when clicked again; put the real state back.
                NotifyRoutingChanged();
                return;
            }

            Defer(() => _ = Panel.SetRoutingModeCommand.ExecuteAsync(mode));
        }

        // ── Switches ──────────────────────────────────────────────────────────

        public bool IsSystemProxyOn
        {
            get => Panel.IsSystemProxyEnabled;
            set
            {
                if (value == Panel.IsSystemProxyEnabled || !CanToggleSystemProxy) return;
                Defer(() => _ = Panel.SetProxyModeCommand.ExecuteAsync(value ? "system" : "manual"));
            }
        }

        public bool CanToggleSystemProxy => Panel.IsModeToggleEnabled;

        public bool IsTunOn
        {
            get => Panel.IsTunMode;
            set
            {
                if (value == Panel.IsTunMode || !CanToggleTun) return;
                // Unelevated, turning TUN on raises the elevation prompt; MainWindow closes the
                // panel and brings itself back to host it.
                Defer(() => Panel.IsTunMode = value);
            }
        }

        public bool CanToggleTun => Panel.IsTunToggleEnabled;

        // ── Change tracking ───────────────────────────────────────────────────

        private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.ActiveServerName):
                    OnPropertyChanged(nameof(ServerName));
                    break;
                // Also raised on every IsRunning change, which moves the list's connected dot.
                case nameof(MainViewModel.DisplayedServer):
                    TrackServer();
                    QueueRefresh();
                    break;
            }
        }

        private void OnPanelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(ControlPanelViewModel.IsRunning):
                    OnPropertyChanged(nameof(IsConnected));
                    NotifyStatusChanged();
                    break;
                case nameof(ControlPanelViewModel.IsReapplying):
                    OnPropertyChanged(nameof(IsBusy));
                    NotifyStatusChanged();
                    OpenNodePickerCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(ControlPanelViewModel.CanStartStop):
                    ToggleConnectionCommand.NotifyCanExecuteChanged();
                    break;
                case nameof(ControlPanelViewModel.RoutingMode):
                case nameof(ControlPanelViewModel.IsCustomConfigActive):
                    NotifyRoutingChanged();
                    break;
                case nameof(ControlPanelViewModel.IsBuiltInConfigEnabled):
                    OnPropertyChanged(nameof(CanChangeRouting));
                    break;
                case nameof(ControlPanelViewModel.IsSystemProxyEnabled):
                    OnPropertyChanged(nameof(IsSystemProxyOn));
                    break;
                case nameof(ControlPanelViewModel.IsModeToggleEnabled):
                    OnPropertyChanged(nameof(CanToggleSystemProxy));
                    break;
                case nameof(ControlPanelViewModel.IsTunMode):
                    OnPropertyChanged(nameof(IsTunOn));
                    break;
                case nameof(ControlPanelViewModel.IsTunToggleEnabled):
                    OnPropertyChanged(nameof(CanToggleTun));
                    break;
            }
        }

        private void OnServerPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                // ActiveServerName reads the name off this entry but is not raised on a rename.
                case nameof(ServerEntry.Name):
                    OnPropertyChanged(nameof(ServerName));
                    break;
                // Also what RefreshProtocolColor raises after a palette edit.
                case nameof(ServerEntry.Protocol):
                    OnPropertyChanged(nameof(ProtocolText));
                    OnPropertyChanged(nameof(Protocol));
                    break;
            }
        }

        private void OnServersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

        private void TrackServer()
        {
            var server = _main.DisplayedServer;
            if (ReferenceEquals(server, _server)) return;

            if (_server is not null) _server.PropertyChanged -= OnServerPropertyChanged;
            _server = server;
            if (_server is not null) _server.PropertyChanged += OnServerPropertyChanged;

            OnPropertyChanged(nameof(ProtocolText));
            OnPropertyChanged(nameof(Protocol));
            OnPropertyChanged(nameof(ProtocolVisibility));
            OnPropertyChanged(nameof(NodeLabelVisibility));
        }

        private void NotifyStatusChanged()
        {
            OnPropertyChanged(nameof(ShowsRunning));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ConnectedDotVisibility));
            OnPropertyChanged(nameof(IdleDotVisibility));
        }

        private void NotifyRoutingChanged()
        {
            OnPropertyChanged(nameof(IsSmartRouting));
            OnPropertyChanged(nameof(IsGlobalRouting));
        }

        /// <summary>
        /// Runs a command once the binding update that requested it has unwound. The commands
        /// raise the very properties the requesting control is bound to — TUN even reverts its
        /// own toggle synchronously — and deferring keeps that echo from re-entering a control
        /// that is still raising its own change.
        /// </summary>
        private void Defer(DispatcherQueueHandler action) => _dispatcher.TryEnqueue(action);

        public void Dispose()
        {
            _disposed = true;
            _main.PropertyChanged -= OnMainPropertyChanged;
            Panel.PropertyChanged -= OnPanelPropertyChanged;
            _servers.CollectionChanged -= OnServersCollectionChanged;
            if (_server is not null) _server.PropertyChanged -= OnServerPropertyChanged;
            _server = null;
        }
    }
}
