using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XrayUI.Helpers;
using XrayUI.Models;
using XrayUI.Services;

namespace XrayUI.ViewModels
{
    public enum ServerSortMode
    {
        Default,
        Active,
        Protocol,
        Latency,
    }

    public sealed partial class ServerListViewModel : ObservableObject, IDisposable
    {
        private const string AllChipKey            = "__all__";
        private const string UngroupedChipKey      = "__ungrouped__";
        private const string FavoritesChipKey      = "__favorites__";
        private const string SubscriptionUserAgent = "v2rayN/7.22";
        // For providers that only serve a Clash/mihomo config, or only send subscription-userinfo, to
        // a Clash-looking UA. Most backends key on the "clash" substring.
        private const string ClashUserAgent        = "clash-verge/v2.5.2";
        // The traffic/expiry probe is best-effort and headers-only. Shorter than the client's own
        // timeout, so a stalled one can't hold up a finished refresh for all of that.
        private static readonly TimeSpan SubscriptionMetaTimeout = TimeSpan.FromSeconds(8);

        // Localized labels — looked up lazily so language changes apply at startup.
        private static string AllChipName     => L.ServerList_AllServers;
        private static string UngroupedName   => L.ServerList_Ungrouped;
        private static string FavoritesName   => L.ServerList_Favorites;
        private static string UnnamedSubLabel => L.ServerList_UnnamedSub;
        private static string OrphanSubLabel  => L.ServerList_OrphanSub;

        // What a subscription is called in the UI. Shared by the filter chips and the detail
        // pane's group row so the two can't drift apart on the unnamed-subscription fallback.
        private static string SubscriptionLabel(SubscriptionEntry sub)
            => string.IsNullOrWhiteSpace(sub.Name) ? UnnamedSubLabel : sub.Name;

        private static readonly HttpClient Http = CreateSubscriptionHttpClient();

        private static HttpClient CreateSubscriptionHttpClient()
        {
            // Covers the whole operation, body included. A subscription is small, so anything slower
            // would only delay the same error, and Update all multiplies the wait by
            // ceil(count / SubscriptionRefreshBatchRunner.MaxConcurrency).
            var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new RunningCoreOrSystemProxy(),
                UseProxy = true,
            })
            { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(SubscriptionUserAgent);
            return client;
        }

        /// <summary>Set by MainViewModel: the local proxy URL while the core is running, null
        /// otherwise. Static because the shared <see cref="Http"/> client is; wired once at
        /// composition time.</summary>
        internal static Func<string?>? GetLocalProxyUrl { get; set; }

        /// <summary>
        /// Fetches subscriptions through the running core's local proxy rather than the Windows proxy
        /// settings. In manual mode those stay untouched, so a default HttpClient would go direct, fail
        /// on proxy-only links and, because a failed attempt advances the schedule anchor, silently
        /// burn the whole interval. GetProxy is consulted per request, so start/stop and port edits
        /// need no new client. Without a local port it falls back to the system default.
        /// </summary>
        private sealed class RunningCoreOrSystemProxy : IWebProxy
        {
            public ICredentials? Credentials { get; set; }

            public Uri? GetProxy(Uri destination) =>
                GetLocalProxyUrl?.Invoke() is { } proxyUrl
                    ? new Uri(proxyUrl)
                    : HttpClient.DefaultProxy.GetProxy(destination);

            public bool IsBypassed(Uri host) =>
                GetLocalProxyUrl?.Invoke() is null && HttpClient.DefaultProxy.IsBypassed(host);
        }

        private readonly IDialogService     _dialogs;
        private readonly SettingsService    _settings;
        private readonly LatencyProbeService _latencyProbe;
        private readonly RealLatencyProbeService _realLatencyProbe;
        private readonly SemaphoreSlim      _settingsWriteLock = new(1, 1);
        private readonly SemaphoreSlim      _serversWriteLock  = new(1, 1);
        private readonly SubscriptionRefreshBatchRunner _subscriptionRefreshRunner = new();
        private readonly HashSet<string> _refreshingSubscriptionIds = [with(StringComparer.Ordinal)];
        private const int MaxConcurrentProbes = 16;
        private readonly List<ServerEntry> _selectedServers = [];
        private bool _disposed;

        // ── Grouping state ────────────────────────────────────────────────────
        private bool _suppressRebuild;
        // True while RebuildAll runs. RebuildGroupChips recreates every chip, and re-asserting
        // SelectedChip (or the latency-sort fallback) would otherwise rebuild the visible list right
        // before RebuildAll's own final call does.
        private bool _rebuildAllInProgress;
        private List<SubscriptionEntry> _knownSubscriptions = [];
        private bool _scheduledRefreshRunning;

        public ObservableCollection<ServerGroupChip> GroupChips { get; } = [];

        public ServerListViewModel(IDialogService dialogs, SettingsService settings, LatencyProbeService latencyProbe, RealLatencyProbeService realLatencyProbe)
        {
            _dialogs  = dialogs;
            _settings = settings;
            _latencyProbe = latencyProbe;
            _realLatencyProbe = realLatencyProbe;
            Servers = [];
            SearchQuery = string.Empty;

            ProtocolColorStore.ColorsChanged += OnProtocolColorsChanged;
        }

        private void OnProtocolColorsChanged(object? sender, EventArgs e)
        {
            foreach (var s in Servers)
                s.RefreshProtocolColor();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ProtocolColorStore.ColorsChanged -= OnProtocolColorsChanged;
            Servers.CollectionChanged -= OnServersCollectionChanged;
            foreach (var server in _selectedServers)
            {
                server.PropertyChanged -= OnSelectedItemPropertyChanged;
            }
            _settingsWriteLock.Dispose();
            _serversWriteLock.Dispose();
            _subscriptionRefreshRunner.Dispose();
        }

        [ObservableProperty]
        public partial ObservableCollection<ServerEntry> Servers { get; set; }

        partial void OnServersChanging(ObservableCollection<ServerEntry> oldValue, ObservableCollection<ServerEntry> newValue)
            => oldValue?.CollectionChanged -= OnServersCollectionChanged;

        partial void OnServersChanged(ObservableCollection<ServerEntry> value)
        {
            value?.CollectionChanged += OnServersCollectionChanged;
            NotifySelectedServerRunStateChanged();
        }

        [ObservableProperty]
        public partial ServerGroupChip? SelectedChip { get; set; }

        partial void OnSelectedChipChanged(ServerGroupChip? value)
        {
            OnPropertyChanged(nameof(CanSortByActive));

            // When leaving the All chip while sorting by active server, fall back to default
            // to avoid a disabled menu item remaining checked.
            if (SortMode == ServerSortMode.Active && !CanSortByActive)
            {
                SortMode = ServerSortMode.Default;
                return;
            }

            if (!_rebuildAllInProgress)
                RebuildGroupedView();
            OnPropertyChanged(nameof(CanReorderInCurrentChip));
        }

        public bool CanReorderInCurrentChip =>
            string.IsNullOrWhiteSpace(SearchQuery)
            && SortMode == ServerSortMode.Default
            && VisibleServers.Count > 1
            && !HasMultipleSelectedServers;

        [ObservableProperty]
        public partial ServerSortMode SortMode { get; set; }

        partial void OnSortModeChanged(ServerSortMode value)
        {
            OnPropertyChanged(nameof(IsSortDefault));
            OnPropertyChanged(nameof(IsSortActive));
            OnPropertyChanged(nameof(IsSortProtocol));
            OnPropertyChanged(nameof(IsSortLatency));
            OnPropertyChanged(nameof(CanReorderInCurrentChip));
            if (!_rebuildAllInProgress)
                RebuildGroupedView();
        }

        // Active-server sorting is only available for chip = All; other chips should not
        // promote a single active server to the top of the subset.
        public bool CanSortByActive => SelectedChip?.Kind == ServerGroupChip.ChipKind.All;

        // There is nothing to order by until a server has been probed.
        public bool CanSortByLatency => Servers.Any(s => s.LatencyMs.HasValue);

        // Shadow props for RadioMenuFlyoutItem.IsChecked TwoWay binding.
        public bool IsSortDefault
        {
            get => SortMode == ServerSortMode.Default;
            set { if (value) SortMode = ServerSortMode.Default; }
        }

        public bool IsSortActive
        {
            get => SortMode == ServerSortMode.Active;
            set { if (value) SortMode = ServerSortMode.Active; }
        }

        public bool IsSortProtocol
        {
            get => SortMode == ServerSortMode.Protocol;
            set { if (value) SortMode = ServerSortMode.Protocol; }
        }

        public bool IsSortLatency
        {
            get => SortMode == ServerSortMode.Latency;
            set { if (value) SortMode = ServerSortMode.Latency; }
        }

        public bool SelectAllGroup()
        {
            var allChip = GroupChips.FirstOrDefault(c => c.Kind == ServerGroupChip.ChipKind.All);
            if (allChip == null || SelectedChip?.Kind == ServerGroupChip.ChipKind.All)
                return false;

            SelectedChip = allChip;
            return true;
        }

        [ObservableProperty]
        public partial string? SearchQuery { get; set; }

        partial void OnSearchQueryChanged(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && SelectAllGroup())
                return;

            RebuildGroupedView();
        }

        public bool IsChipBarVisible =>
            GroupChips.Count > 0;

        public bool IsFilterBarVisible =>
            IsChipBarVisible && IsFilterPanelOpen;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsFilterBarVisible))]
        public partial bool IsFilterPanelOpen { get; set; }

        partial void OnSelectedServerChanged(ServerEntry? value)
        {
            ServerEntry[] selection = value is null ? [] : [value];
            SetSelectedServers(selection);
            _persistSelectionChain = PersistSelectedServerIdAsync(_persistSelectionChain, value?.Id);
        }

        private Task _persistSelectionChain = Task.CompletedTask;

        /// <summary>Persists the selection for the next launch. Chained, so saves can't land out of
        /// order; a value superseded during a burst is dropped.</summary>
        private async Task PersistSelectedServerIdAsync(Task previous, string? id)
        {
            try { await previous; } catch { }
            try
            {
                // Let synchronous changes (such as replacing a subscription) settle first.
                await Task.Yield();
                if (!string.Equals(id, SelectedServer?.Id, StringComparison.Ordinal)) return;

                var s = await _settings.LoadSettingsAsync();
                if (string.Equals(s.LastSelectedServerId, id, StringComparison.Ordinal)) return;
                s.LastSelectedServerId = id;
                await _settings.SaveSettingsAsync(s);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ServerList] Persist selection failed: {ex.Message}");
            }
        }

        [ObservableProperty]
        public partial bool IsProxyRunning { get; set; }

        /// <summary>Set by MainViewModel: hands the running session over to the selected server, for
        /// when a subscription refresh replaces the node that carries it.</summary>
        public Func<Task>? RequestSwitchToSelectedServer { get; set; }

        partial void OnIsProxyRunningChanged(bool value)
        {
            NotifyServerActionStateChanged();
            if (SortMode == ServerSortMode.Active)
                RebuildGroupedView();
        }

        public bool IsSelectedServerLocked => IsProxyRunning && SelectedServer?.IsActive == true;

        public int SelectedServerCount =>
            _selectedServers.Count > 0 ? _selectedServers.Count : (SelectedServer is null ? 0 : 1);

        public bool HasMultipleSelectedServers => _selectedServers.Count > 1;

        public bool HasLockedSelectedServer => IsProxyRunning && (
            _selectedServers.Count > 0
                ? _selectedServers.Any(s => s.IsActive)
                : SelectedServer?.IsActive == true);

        public bool CanEditSelectedServer => SelectedServer != null
            && !HasMultipleSelectedServers
            && !IsSelectedServerLocked;

        public bool CanRemoveSelectedServer => SelectedServerCount > 0 && !HasLockedSelectedServer;

        public bool CanRunSelectedServer => CanRunServer(SelectedServer);

        public bool CanRunServer(ServerEntry? server)
        {
            if (server is null) return false;
            if (!server.IsChain) return true;

            return IsResolvableChainEndpoint(server.ChainEntryServerId)
                   && IsResolvableChainEndpoint(server.ChainExitServerId)
                   && !string.Equals(
                       server.ChainEntryServerId,
                       server.ChainExitServerId,
                       StringComparison.Ordinal);
        }

        private bool IsResolvableChainEndpoint(string serverId)
        {
            return !string.IsNullOrWhiteSpace(serverId)
                   && Servers.Any(server =>
                       !server.IsChain
                       && string.Equals(server.Id, serverId, StringComparison.Ordinal));
        }

        private List<ServerEntry> GetSelectedServersSnapshot() => _selectedServers.Count > 0
            ? [.. _selectedServers]
            : SelectedServer is { } server ? [server] : [];

        public void SetSelectedServers(IReadOnlyList<ServerEntry> selectedServers)
        {
            foreach (var server in _selectedServers)
                server.PropertyChanged -= OnSelectedItemPropertyChanged;

            _selectedServers.Clear();
            _selectedServers.AddRange(selectedServers);

            foreach (var server in _selectedServers)
                server.PropertyChanged += OnSelectedItemPropertyChanged;

            NotifyServerActionStateChanged();
        }

        // ── Search ────────────────────────────────────────────────────────────

        private const int MaxSearchSuggestions = 20;

        public IReadOnlyList<ServerEntry> SearchServers(string query)
        {
            return Servers
                .Where(s => s.MatchesNameSearch(query))
                .Take(MaxSearchSuggestions)
                .ToArray();
        }

        // ── Persistence ───────────────────────────────────────────────────────

        public async Task LoadServersAsync()
        {
            var listTask     = _settings.LoadServersAsync();
            var settingsTask = _settings.LoadSettingsAsync();
            await Task.WhenAll(listTask, settingsTask);

            _knownSubscriptions = settingsTask.Result.Subscriptions is { } subscriptions ? [.. subscriptions] : [];

            MutateServersInBatch(() =>
            {
                foreach (var s in listTask.Result)
                    Servers.Add(s);
            });

            if (Servers.Count > 0 && SelectedServer == null)
            {
                var lastId = settingsTask.Result.LastSelectedServerId;
                SelectedServer = (!string.IsNullOrEmpty(lastId)
                    ? Servers.FirstOrDefault(x => string.Equals(x.Id, lastId, StringComparison.Ordinal))
                    : null)
                    ?? Servers[0];
            }
            ServersChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Raised after the list is loaded from or saved to servers.json.</summary>
        public event EventHandler? ServersChanged;

        // Serializes the servers.json writers. SaveServersAsync snapshots at once but commits later,
        // so of two overlapping saves the older snapshot could land last. The wait resumes on the UI
        // thread, so whoever holds the lock snapshots the newest list.
        private async Task SaveAsync()
        {
            await _serversWriteLock.WaitAsync();
            try
            {
                await _settings.SaveServersAsync(Servers);
            }
            finally
            {
                _serversWriteLock.Release();
            }
            ServersChanged?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler? RevealSelectionRequested;

        public void RevealServer(ServerEntry server)
        {
            SearchQuery = string.Empty;
            SelectAllGroup();
            SelectedServer = server;
            RevealSelectionRequested?.Invoke(this, EventArgs.Empty);
        }

        public async Task SaveOrderAsync()
        {
            // Search results are not reorderable, so VisibleServers maps cleanly to either
            // all servers or the currently selected group.
            if (CanReorderInCurrentChip)
            {
                var newOrder = VisibleServers.ToList();
                if (newOrder.Count > 0)
                {
                    Dictionary<ServerEntry, int> positions = [with(capacity: Servers.Count)];
                    for (int i = 0; i < Servers.Count; i++)
                        positions[Servers[i]] = i;

                    var slots = newOrder
                        .Where(positions.ContainsKey)
                        .Select(s => positions[s])
                        .OrderBy(i => i)
                        .ToList();

                    if (slots.Count == newOrder.Count)
                    {
                        MutateServersInBatch(() =>
                        {
                            for (int i = 0; i < newOrder.Count; i++)
                            {
                                var entry      = newOrder[i];
                                var currentIdx = Servers.IndexOf(entry);
                                var targetIdx  = slots[i];
                                if (currentIdx >= 0 && currentIdx != targetIdx)
                                    Servers.Move(currentIdx, targetIdx);
                            }
                        }, rebuild: false);
                    }
                }
            }

            await SaveAsync();
        }

        private void MutateServersInBatch(Action mutate, bool rebuild = true)
        {
            _suppressRebuild = true;
            try
            {
                mutate();
            }
            finally
            {
                _suppressRebuild = false;
                if (rebuild) RebuildAll();
                NotifySelectedServerRunStateChanged();
            }
        }

        private void RebuildAll()
        {
            _rebuildAllInProgress = true;
            try
            {
                // A refresh or an import can replace every probed entry and leave a latency sort with
                // nothing to order by; don't keep a disabled menu item checked.
                if (SortMode == ServerSortMode.Latency && !CanSortByLatency)
                    SortMode = ServerSortMode.Default;

                OnPropertyChanged(nameof(CanSortByLatency));
                OnPropertyChanged(nameof(IsSortDefault));
                OnPropertyChanged(nameof(IsSortLatency));

                RebuildGroupChips();
            }
            finally
            {
                _rebuildAllInProgress = false;
            }
            RebuildGroupedView();
        }

        // ── Grouping logic ────────────────────────────────────────────────────

        private void OnServersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_suppressRebuild) return;
            // Move events come from intra-group drag-reorder; membership is unchanged.
            if (e.Action == NotifyCollectionChangedAction.Move) return;

            RebuildAll();
            NotifySelectedServerRunStateChanged();
        }

        private void RebuildGroupChips()
        {
            // Only membership matters. Duplicate subscription IDs may refer to multiple rows.
            HashSet<string> subscriptionIds = [with(StringComparer.Ordinal)];
            bool hasUngrouped = false;
            bool hasFavorites = false;
            foreach (var server in Servers)
            {
                hasFavorites |= server.IsFavorite;
                if (string.IsNullOrEmpty(server.SubscriptionId))
                    hasUngrouped = true;
                else
                    subscriptionIds.Add(server.SubscriptionId);
            }

            var previouslySelectedKey = ChipKey(SelectedChip);
            GroupChips.Clear();

            GroupChips.Add(new ServerGroupChip
            {
                Kind        = ServerGroupChip.ChipKind.All,
                DisplayName = AllChipName,
            });

            if (hasFavorites)
            {
                GroupChips.Add(new ServerGroupChip
                {
                    Kind        = ServerGroupChip.ChipKind.Favorites,
                    DisplayName = FavoritesName,
                });
            }

            foreach (var sub in _knownSubscriptions)
            {
                if (!subscriptionIds.Contains(sub.Id)) continue;
                GroupChips.Add(new ServerGroupChip
                {
                    Kind           = ServerGroupChip.ChipKind.Subscription,
                    DisplayName    = SubscriptionLabel(sub),
                    SubscriptionId = sub.Id,
                    Subscription   = sub,
                });
            }

            // Surface orphan subscription IDs (present on nodes but not in _knownSubscriptions)
            // so users can find and clean up nodes left behind by a deleted subscription.
            subscriptionIds.ExceptWith(_knownSubscriptions.Select(static sub => sub.Id));
            foreach (var id in subscriptionIds)
            {
                GroupChips.Add(new ServerGroupChip
                {
                    Kind           = ServerGroupChip.ChipKind.Subscription,
                    DisplayName    = OrphanSubLabel,
                    SubscriptionId = id,
                    Subscription   = null,
                });
            }

            if (hasUngrouped)
            {
                GroupChips.Add(new ServerGroupChip
                {
                    Kind        = ServerGroupChip.ChipKind.Ungrouped,
                    DisplayName = UngroupedName,
                });
            }

            ServerGroupChip? toSelect = null;
            if (previouslySelectedKey != null)
                toSelect = GroupChips.FirstOrDefault(c => ChipKey(c) == previouslySelectedKey);
            toSelect ??= GroupChips.FirstOrDefault();

            if (!ReferenceEquals(SelectedChip, toSelect))
            {
                SelectedChip = toSelect;
            }

            OnPropertyChanged(nameof(IsChipBarVisible));
            OnPropertyChanged(nameof(IsFilterBarVisible));
        }

        /// <summary>
        /// The group a node belongs to: its subscription, or the ungrouped label for a manual node.
        /// Uses the labels of the chips in <see cref="RebuildGroupChips"/>, orphans included. Favorites
        /// is a flag rather than a group, so it never appears here.
        /// </summary>
        public string GetGroupDisplayName(ServerEntry? server)
        {
            if (server is null) return string.Empty;
            if (string.IsNullOrEmpty(server.SubscriptionId)) return UngroupedName;

            var sub = _knownSubscriptions.FirstOrDefault(s => s.Id == server.SubscriptionId);
            if (sub is null) return OrphanSubLabel;

            return SubscriptionLabel(sub);
        }

        private static string? ChipKey(ServerGroupChip? chip) => chip?.Kind switch
        {
            ServerGroupChip.ChipKind.All          => AllChipKey,
            ServerGroupChip.ChipKind.Ungrouped    => UngroupedChipKey,
            ServerGroupChip.ChipKind.Favorites    => FavoritesChipKey,
            ServerGroupChip.ChipKind.Subscription => chip!.SubscriptionId,
            _                                     => null,
        };

        private void RebuildGroupedView()
        {
            var query = (SearchQuery ?? string.Empty).Trim();
            IEnumerable<ServerEntry> candidates = SelectedChip?.Kind switch
            {
                ServerGroupChip.ChipKind.Subscription =>
                    Servers.Where(s => s.SubscriptionId == (SelectedChip.SubscriptionId ?? string.Empty)),
                ServerGroupChip.ChipKind.Ungrouped =>
                    Servers.Where(s => string.IsNullOrEmpty(s.SubscriptionId)),
                ServerGroupChip.ChipKind.Favorites =>
                    Servers.Where(s => s.IsFavorite),
                _ => Servers,
            };

            var filtered = query.Length == 0 ? candidates : candidates.Where(s => s.MatchesNameSearch(query));
            IEnumerable<ServerEntry> ordered = SortMode switch
            {
                ServerSortMode.Active =>
                    filtered.OrderBy(s => s.IsActive ? 0 : 1),
                ServerSortMode.Protocol =>
                    filtered.OrderBy(s => s.Protocol ?? string.Empty, StringComparer.OrdinalIgnoreCase),
                ServerSortMode.Latency =>
                    filtered
                        .OrderBy(s => LatencySortBucket(s.LatencyMs))
                        .ThenBy(s => s.LatencyMs ?? int.MaxValue),
                _ => filtered,
            };

            ReplaceVisibleServers(ordered);
            OnPropertyChanged(nameof(CanReorderInCurrentChip));
        }

        // Real results first, then failures (negative), then untested (null).
        private static int LatencySortBucket(int? latencyMs) => latencyMs switch
        {
            null   => 2,
            < 0    => 1,
            _      => 0,
        };

        /// <summary>
        /// Raised when a subscription is added, edited or deleted. A rename changes what a node's group
        /// is called without touching the node itself.
        /// </summary>
        public event Action? GroupNamesChanged;

        private void OnSelectedItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ServerEntry.Protocol)
                or nameof(ServerEntry.ChainEntryServerId)
                or nameof(ServerEntry.ChainExitServerId))
            {
                NotifySelectedServerRunStateChanged();
            }

            if (e.PropertyName == nameof(ServerEntry.IsActive))
            {
                NotifyServerActionStateChanged();
                if (SortMode == ServerSortMode.Active)
                    RebuildGroupedView();
            }
        }

        private void NotifyServerActionStateChanged()
        {
            OnPropertyChanged(nameof(IsSelectedServerLocked));
            OnPropertyChanged(nameof(SelectedServerCount));
            OnPropertyChanged(nameof(HasMultipleSelectedServers));
            OnPropertyChanged(nameof(HasLockedSelectedServer));
            OnPropertyChanged(nameof(CanEditSelectedServer));
            OnPropertyChanged(nameof(CanRemoveSelectedServer));
            OnPropertyChanged(nameof(CanReorderInCurrentChip));
            NotifySelectedServerRunStateChanged();
        }

        private void NotifySelectedServerRunStateChanged()
        {
            OnPropertyChanged(nameof(CanRunSelectedServer));
        }

        // ── Latency batch test ────────────────────────────────────────────────

        // Flat property (not a nested Command.IsRunning x:Bind) so the button's spinner
        // binding stays WUI2010-safe.
        [ObservableProperty]
        public partial bool IsTestingLatencies { get; private set; }

        // Business code (CLAUDE.md convention), set from the test button's right-click menu:
        //   "connect" → TCP handshake to the server endpoint (no core needed)
        //   "real"    → HTTP round-trip routed through a throwaway xray core (v2rayN "real delay")
        // Keep the default in sync with TestModeRealItem.IsChecked in ServerListControl.xaml.
        [ObservableProperty]
        public partial string LatencyTestMode { get; set; } = "real";

        // Results stream into the visible rows as each probe completes.
        [RelayCommand]
        private async Task TestAllLatencies()
        {
            var servers = VisibleServers.ToList();

            if (servers.Count == 0) return;

            IsTestingLatencies = true;
            _latencySortUnlocked = false;
            _latencySortRefreshPending = false;
            try
            {
                await ProbeLatenciesAsync(servers);
            }
            finally
            {
                // Latencies stream in during the sweep, but the list is rebuilt once, at the end. The
                // pending flag is cleared first, so an exception can't leak it into the next run.
                var refreshLatencySort = _latencySortRefreshPending
                    && SortMode == ServerSortMode.Latency;
                _latencySortRefreshPending = false;
                IsTestingLatencies = false;

                if (refreshLatencySort)
                    RebuildGroupedView();
            }
        }

        // The probe LatencyTestMode picks. Both are handed the whole list (Servers) next to the
        // nodes under test: a chain resolves its hops from it, and a hop may sit outside them.
        private Task ProbeLatenciesAsync(List<ServerEntry> servers) =>
            LatencyTestMode == "real"
                ? TestRealLatenciesAsync(servers)
                : TestConnectLatenciesAsync(servers);

        private async Task TestConnectLatenciesAsync(List<ServerEntry> servers)
        {
            using var throttle = new SemaphoreSlim(MaxConcurrentProbes);
            var timeout = TimeSpan.FromSeconds(3);

            var tasks = servers.Select(async server =>
            {
                await throttle.WaitAsync();
                try
                {
                    // No ConfigureAwait(false): ApplyLatencyResult updates bound state, so it has to
                    // resume on the UI thread.
                    var result = await _latencyProbe.ProbeAsync(server, Servers, timeout);
                    ApplyLatencyResult(server, result.Status == LatencyProbeStatus.Success
                        ? result.Milliseconds ?? -1
                        : -1);
                }
                finally
                {
                    throttle.Release();
                }
            });

            await Task.WhenAll(tasks);
        }

        private Task TestRealLatenciesAsync(List<ServerEntry> servers)
            => _realLatencyProbe.ProbeAllAsync(servers, Servers, ApplyLatencyResult);

        // Single-node test from a row's context menu, through the sweep's own probe so the two
        // numbers compare. Progress shows only on the row: IsTestingLatencies stays false.
        [RelayCommand]
        private async Task TestServerLatency(ServerEntry? server)
        {
            if (server is null || !CanTestServerLatency(server))
                return;

            server.IsTestingLatency = true;
            try
            {
                await ProbeLatenciesAsync([server]);
            }
            catch (Exception ex)
            {
                // Fired from a menu click nobody awaits: a throw here would take the app down.
                Debug.WriteLine($"[Latency] Single-node test failed for {server.Id}: {ex}");
                ApplyLatencyResult(server, -1);
            }
            finally
            {
                server.IsTestingLatency = false;
            }
        }

        // Not while this row or a sweep is testing, nor for a chain that can't run, which is the
        // Start button's own gate.
        public bool CanTestServerLatency(ServerEntry server) =>
            !server.IsTestingLatency
            && !IsTestingLatencies
            && CanRunServer(server);

        // Shared by both probe modes, always on the UI thread: records the latency and unlocks the
        // latency sort on the first result. With that sort on, it re-sorts at once for a single test
        // and at the end of a sweep.
        private bool _latencySortUnlocked;
        private bool _latencySortRefreshPending;
        private void ApplyLatencyResult(ServerEntry server, int latencyMs)
        {
            server.LatencyMs = latencyMs;

            if (!_latencySortUnlocked)
            {
                _latencySortUnlocked = true;
                OnPropertyChanged(nameof(CanSortByLatency));
            }

            if (SortMode != ServerSortMode.Latency)
                return;

            if (IsTestingLatencies)
                _latencySortRefreshPending = true;
            else
                RebuildGroupedView();
        }

        // ── Import via link ───────────────────────────────────────────────────

        [RelayCommand]
        private async Task ImportFromLink()
        {
            var text = await _dialogs.ShowImportLinkDialogAsync();
            if (text == null) return;

            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            ServerEntry? lastAdded = null;

            MutateServersInBatch(() =>
            {
                foreach (var line in lines)
                {
                    if (NodeLinkParser.Parse(line) is not { } entry) continue;

                    if (string.IsNullOrWhiteSpace(entry.Name))
                    {
                        var host = NodeLinkSerializer.FormatHost(entry.Host);
                        entry.Name = entry.Port > 0 ? $"{host}:{entry.Port}" : host;
                    }

                    Servers.Add(entry);
                    lastAdded = entry;
                }
            });

            if (lastAdded is null)
            {
                await _dialogs.ShowErrorAsync(L.Import_ParseFailed, L.Import_ParseFailedMsg);
                return;
            }

            SelectedServer = lastAdded;
            await SaveAsync();
        }

        // ── Subscriptions ─────────────────────────────────────────────────────

        /// <summary>
        /// One bounded fan-out and one error policy for manual and scheduled batches. The entries are a
        /// snapshot, so editing or deleting subscriptions mid-batch can't invalidate the enumeration.
        /// </summary>
        private async Task RefreshSubscriptionsAsync(
            IReadOnlyList<SubscriptionEntry> subscriptions,
            Action<int, int>? progress = null)
        {
            List<SubscriptionEntry> reserved = [with(capacity: subscriptions.Count)];
            foreach (var sub in subscriptions)
            {
                if (_refreshingSubscriptionIds.Add(sub.Id))
                    reserved.Add(sub);
            }

            var skipped = subscriptions.Count - reserved.Count;
            if (skipped > 0)
                progress?.Invoke(skipped, subscriptions.Count);

            await _subscriptionRefreshRunner.RunAsync(
                reserved,
                async sub =>
                {
                    string? fetchedUrl = null;
                    try
                    {
                        fetchedUrl = await RefreshSubscriptionAsync(sub);
                    }
                    catch (Exception ex)
                    {
                        sub.LastError = Loc.Format("Subscription_UpdateFailed", ex.Message);
                        Debug.WriteLine($"[Subscriptions] Refresh failed for {sub.Id}: {ex}");
                        if (!IsKnownSubscription(sub)) return;
                        try
                        {
                            await UpsertSubscriptionAsync(sub);
                        }
                        catch (Exception persistEx)
                        {
                            Debug.WriteLine(
                                $"[Subscriptions] Failed to persist refresh error for {sub.Id}: {persistEx}");
                        }
                    }
                    finally
                    {
                        // Released when this entry finishes, not when the batch does: a batch-wide
                        // release would keep its refresh button dead until the slowest entry completes,
                        // and could strip a reservation a newer batch took for the same id meanwhile.
                        _refreshingSubscriptionIds.Remove(sub.Id);
                    }

                    // A URL edit saved after the refetch loop's last look was denied its own refetch by
                    // the reservation just released. Everything from that release to the reserve inside
                    // the carry runs synchronously on the UI thread, so nothing can take the id in
                    // between. Not awaited: this lambda holds one of the runner's slots, and nested
                    // batches could exhaust them.
                    if (fetchedUrl is not null &&
                        !string.Equals(fetchedUrl, sub.Url, StringComparison.Ordinal) &&
                        IsKnownSubscription(sub))
                        _ = CarryMissedUrlEditAsync(sub);
                },
                (completed, _) => progress?.Invoke(skipped + completed, subscriptions.Count));
        }

        /// <summary>
        /// Runs the refetch a URL edit was denied, see <see cref="RefreshSubscriptionsAsync"/>. A
        /// different link is a different account, so the old figures are dropped first.
        /// </summary>
        private async Task CarryMissedUrlEditAsync(SubscriptionEntry sub)
        {
            try
            {
                sub.Usage = default;
                await RefreshSubscriptionsAsync((SubscriptionEntry[])[sub]);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Subscriptions] Carry-over refresh failed for {sub.Id}: {ex}");
            }
        }

        /// <summary>
        /// False once the entry was deleted or replaced, and an in-flight refresh has to drop its
        /// result. By reference, not id: a preset import rebuilds the list with entries that keep their
        /// exported ids, and the stale object's upsert would overwrite the imported name, URL and
        /// cleared schedule.
        /// </summary>
        private bool IsKnownSubscription(SubscriptionEntry sub) =>
            _knownSubscriptions.Any(s => ReferenceEquals(s, sub));

        /// <summary>
        /// An enabled schedule without an anchor comes from a hand-edited settings file. Anchoring it
        /// at startup keeps it from causing an immediate network request.
        /// </summary>
        public async Task InitializeSubscriptionRefreshSchedulesAsync(DateTimeOffset now)
        {
            // Anchor everything first, then persist: the sweep only ever reads the in-memory
            // entries, so it must never observe a half-anchored list across the awaits below.
            List<SubscriptionEntry> anchored = [];
            foreach (var sub in _knownSubscriptions)
            {
                if (sub.IsAutoRefreshEnabled && !sub.LastRefreshAttempt.HasValue)
                {
                    sub.LastRefreshAttempt = now;
                    anchored.Add(sub);
                }
            }

            foreach (var sub in anchored)
            {
                try
                {
                    await UpsertSubscriptionAsync(sub);
                }
                catch (Exception ex)
                {
                    // Keep the in-memory anchors so this process still waits a full interval.
                    Debug.WriteLine($"[Subscriptions] Failed to persist schedule anchor for {sub.Id}: {ex}");
                }
            }
        }

        /// <summary>
        /// Called by the UI timer, at startup and on connecting. Overlapping sweeps are excluded here,
        /// overlap with a manual refresh of the same entry by the id reservation in
        /// <see cref="RefreshSubscriptionsAsync"/>.
        /// </summary>
        /// <remarks>
        /// Sweeps wait for the proxy: subscription URLs are commonly unreachable without it, and a
        /// failed attempt would spend a whole interval. Nothing is lost, because connecting runs the
        /// sweep again. Manual refresh and Update all are unaffected.
        /// </remarks>
        public async Task RefreshDueSubscriptionsAsync(DateTimeOffset now)
        {
            if (_disposed || _scheduledRefreshRunning || !IsProxyRunning) return;

            var due = _knownSubscriptions
                .Where(sub => SubscriptionRefreshSchedule.IsDue(
                    sub.AutoRefreshIntervalMinutes,
                    sub.LastRefreshAttempt,
                    now))
                .ToList();
            if (due.Count == 0) return;

            _scheduledRefreshRunning = true;
            try
            {
                await RefreshSubscriptionsAsync(due);
            }
            finally
            {
                _scheduledRefreshRunning = false;
            }
        }

        [RelayCommand]
        private Task OpenSubscriptions() => ShowSubscriptionsDialogAsync(startOnManagePage: false);

        public Task OpenSubscriptionsOnManagePageAsync() => ShowSubscriptionsDialogAsync(startOnManagePage: true);

        private async Task ShowSubscriptionsDialogAsync(bool startOnManagePage)
        {
            var vm = new ManageSubscriptionsViewModel(
                _knownSubscriptions,
                RefreshSubscriptionsAsync,
                DeleteSubscriptionAsync,
                EditSubscriptionAsync);

            if (startOnManagePage)
                vm.ShowManagePage();

            var sub = await _dialogs.ShowSubscriptionsDialogAsync(vm);
            if (sub == null) return;

            sub.Id = Guid.NewGuid().ToString("N");
            sub.LastRefreshAttempt = DateTimeOffset.UtcNow;

            var (entries, error) = await FetchSubscriptionNodesAsync(sub);

            if (entries != null)
            {
                MutateServersInBatch(() =>
                {
                    foreach (var e in entries) Servers.Add(e);
                }, rebuild: false);
                sub.LastUpdated = DateTimeOffset.Now;
                sub.LastError   = null;
            }
            else
            {
                sub.LastError = error;
            }

            await UpsertSubscriptionAsync(sub);
            TrackKnownSubscription(sub);
            GroupNamesChanged?.Invoke();
            RebuildAll();

            if (entries != null && SelectedServer == null && Servers.Count > 0)
                SelectedServer = Servers[^1];

            await SaveAsync();

            if (entries == null)
            {
                await _dialogs.ShowErrorAsync(L.Subscription_FetchFailed, error ?? L.Subscription_UnknownError);
            }
        }

        private static async Task<(List<ServerEntry>? entries, string? error)> FetchSubscriptionNodesAsync(SubscriptionEntry sub)
        {
            // Runs alongside the node fetch, headers-only. Not deferred until that fetch shows no
            // header: about 95% of real providers send subscription-userinfo only to a Clash-looking
            // UA, so probing lazily would add a serial round trip to almost every refresh.
            var metaTask = FetchSubscriptionAsync(sub.Url, ClashUserAgent, headersOnly: true, timeout: SubscriptionMetaTimeout);

            var (raw, mainUsage, error) = await FetchSubscriptionAsync(sub.Url, userAgent: null);

            // Applied even if node parsing fails below. The probe wins; the node response covers the
            // few providers that answer any UA. With neither, the previous figures stay. A response
            // that did carry the header is mirrored exactly, so a dropped quota or expiry clears.
            var usage = (await metaTask).usage ?? mainUsage;
            if (usage is { } u)
                sub.Usage = u;

            if (raw == null)
                return (null, error);

            var entries = SubscriptionParser.Parse(raw);

            if (entries.Count == 0)
            {
                // Many providers only serve their Clash config to a Clash-looking UA, so try once more
                // with one. A network error here is ignored: the first fetch succeeded, its content
                // just wasn't parseable, so the NoParsed error below is the accurate outcome.
                var (clashRaw, clashUsage, _) = await FetchSubscriptionAsync(sub.Url, ClashUserAgent);

                // Same UA as the probe, so this response carries the header whenever the probe would
                // have. Worth taking when the probe itself came back empty (typically a timeout).
                if (usage == null && clashUsage is { } cu)
                    sub.Usage = cu;

                if (clashRaw != null)
                    entries = SubscriptionParser.Parse(clashRaw);
            }

            if (entries.Count == 0)
                return (null, L.Subscription_NoParsed);

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (string.IsNullOrEmpty(entry.Name))
                    entry.Name = $"{sub.Name} #{i + 1}";
                entry.SubscriptionId = sub.Id;
            }

            return (entries, null);
        }

        // One subscription request. A null userAgent means the client's default v2rayN UA; headersOnly
        // skips the body, so raw comes back null. Never throws: failures come back in error, and usage
        // is null when the provider didn't send the header.
        private static async Task<(string? raw, SubscriptionUserInfo? usage, string? error)> FetchSubscriptionAsync(
            string url, string? userAgent, bool headersOnly = false, TimeSpan? timeout = null)
        {
            try
            {
                using var cts = timeout is { } t ? new CancellationTokenSource(t) : null;
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (userAgent != null)
                    req.Headers.UserAgent.ParseAdd(userAgent);

                using var resp = await Http.SendAsync(
                    req,
                    headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    cts?.Token ?? CancellationToken.None);
                resp.EnsureSuccessStatusCode();

                return (headersOnly ? null : await resp.Content.ReadAsStringAsync(), ReadUserInfo(resp), null);
            }
            catch (Exception ex)
            {
                return (null, null, ex.Message);
            }
        }

        // `subscription-userinfo` lands on the response or the content headers depending on the server.
        // Null when absent, which the caller reads as "no news" rather than "quota cleared".
        private static SubscriptionUserInfo? ReadUserInfo(HttpResponseMessage resp) =>
            resp.Headers.TryGetValues("subscription-userinfo", out var values) ||
            resp.Content.Headers.TryGetValues("subscription-userinfo", out values)
                ? ParseSubscriptionUserInfo(values.FirstOrDefault())
                : null;

        // Parses `upload=..; download=..; total=..; expire=..` (bytes; expire in unix seconds).
        private static SubscriptionUserInfo ParseSubscriptionUserInfo(string? value)
        {
            long? up = null, down = null, total = null;
            DateTimeOffset? expire = null;
            if (string.IsNullOrWhiteSpace(value))
                return default;

            foreach (var part in value.Split(';'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = kv[0].Trim();
                var val = kv[1].Trim();
                switch (key)
                {
                    case "upload":   if (long.TryParse(val, out var u)) up = u; break;
                    case "download": if (long.TryParse(val, out var d)) down = d; break;
                    case "total":    if (long.TryParse(val, out var t)) total = t; break;
                    case "expire":   if (long.TryParse(val, out var e) && e > 0) expire = DateTimeOffset.FromUnixTimeSeconds(e); break;
                }
            }
            return new SubscriptionUserInfo(up, down, total, expire);
        }

        /// <summary>Returns the URL whose result was recorded, so the caller can spot an edit that
        /// landed after the refetch loop's last look.</summary>
        private async Task<string> RefreshSubscriptionAsync(SubscriptionEntry sub)
        {
            sub.IsBusy = true;
            sub.LastRefreshAttempt = DateTimeOffset.UtcNow;
            try
            {
                var urlAtFetch = sub.Url;
                var (newEntries, error) = await FetchSubscriptionNodesAsync(sub);

                // An edit can change the URL while the fetch is in flight, and its own refetch is
                // skipped by the id reservation. So refetch until the result matches the URL the
                // entry has now.
                while (!string.Equals(urlAtFetch, sub.Url, StringComparison.Ordinal))
                {
                    urlAtFetch = sub.Url;
                    // A different link is a different account. The superseded fetch may have written
                    // the old figures after the edit cleared them, and a provider that sends none
                    // would inherit those.
                    sub.Usage = default;
                    (newEntries, error) = await FetchSubscriptionNodesAsync(sub);
                }

                // Deleted, or replaced by a preset import, while the fetch was in flight: applying
                // the result would bring back the nodes or the old settings entry.
                if (!IsKnownSubscription(sub)) return urlAtFetch;

                if (newEntries == null)
                {
                    sub.LastError = Loc.Format("Subscription_UpdateFailed", error);
                    return urlAtFetch;
                }

                var removed = Servers.Where(s => s.SubscriptionId == sub.Id).ToList();
                var wasSelectedId = SelectedServer?.Id;
                var hadActiveNode = removed.Any(s => s.IsActive);

                // Preserve Ids for nodes that survived the refresh so LastAutoConnectServerId
                // (and any other Id-based reference) keeps pointing at the same logical node.
                Dictionary<string, Queue<ServerEntry>> oldByIdentity = [with(StringComparer.Ordinal)];
                foreach (var s in removed)
                {
                    var key = BuildNodeIdentityKey(s);
                    if (!oldByIdentity.TryGetValue(key, out var matches))
                    {
                        matches = new Queue<ServerEntry>();
                        oldByIdentity[key] = matches;
                    }
                    matches.Enqueue(s);
                }

                HashSet<string> reusedIds = [with(StringComparer.Ordinal)];
                for (int i = 0; i < newEntries.Count; i++)
                {
                    var e = newEntries[i];
                    if (!oldByIdentity.TryGetValue(BuildNodeIdentityKey(e), out var matches)
                        || !matches.TryDequeue(out var match))
                        continue;

                    if (match.IsActive)
                    {
                        // The node carrying the live connection survived: keep its instance, so
                        // _activeServer, the detail panel and the IsActive marker stay valid. Config
                        // outside the identity key (fingerprint, ECH, finalmask, ...) may have
                        // changed, so it is copied over; the session keeps its old parameters until
                        // the next connect.
                        match.CopyConfigFrom(e);
                        newEntries[i] = match;
                        if (!string.IsNullOrWhiteSpace(match.Id))
                            reusedIds.Add(match.Id);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(match.Id) && reusedIds.Add(match.Id))
                        e.Id = match.Id;
                    e.IsFavorite = match.IsFavorite;
                }

                MutateServersInBatch(() =>
                {
                    foreach (var s in removed) Servers.Remove(s);
                    foreach (var e in newEntries) Servers.Add(e);
                });

                if (wasSelectedId != null)
                {
                    // A refreshed node can keep its ID but have a new instance.
                    SelectedServer = Servers.FirstOrDefault(s => s.Id == wasSelectedId)
                                     ?? newEntries.FirstOrDefault()
                                     ?? Servers.FirstOrDefault();
                }

                sub.LastUpdated = DateTimeOffset.Now;
                sub.LastError   = null;

                await SaveAsync();

                // The live node did not survive the refresh: hand the session to the first fresh
                // node instead of leaving a tunnel whose node is gone. Gated on hadActiveNode rather
                // than "no server is active": a preset import also leaves the proxy running with no
                // active marker, and the next unrelated refresh would hijack that session.
                if (hadActiveNode && IsProxyRunning && !Servers.Any(s => s.IsActive) &&
                    RequestSwitchToSelectedServer != null)
                {
                    var fallback = newEntries.FirstOrDefault();
                    if (fallback != null)
                    {
                        SelectedServer = fallback;
                        await RequestSwitchToSelectedServer();
                    }
                }

                return urlAtFetch;
            }
            finally
            {
                try
                {
                    if (IsKnownSubscription(sub))
                        await UpsertSubscriptionAsync(sub);
                }
                finally
                {
                    // After the upsert: the caller releases the id reservation right after this
                    // returns, so the refresh button is never enabled while a click would still hit
                    // it.
                    sub.IsBusy = false;
                }
            }
        }

        // Case-insensitive identifiers (host, protocol, uuid, etc.) are lowercased so a
        // subscription that re-emits "Example.com" still matches a stored "example.com".
        // Case-sensitive material (credentials, paths, base64/hex keys) is only trimmed.
        private static string BuildNodeIdentityKey(ServerEntry s) =>
            string.Join("|",
                NormalizeIdentityPart(s.Protocol),
                NormalizeIdentityPart(s.Host),
                s.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                NormalizeIdentityPart(s.Network),
                NormalizeIdentityPart(s.Security),
                s.Path?.Trim() ?? string.Empty,
                NormalizeIdentityPart(s.WsHost),
                NormalizeIdentityPart(s.Sni),
                NormalizeIdentityPart(s.Encryption),
                s.Username?.Trim() ?? string.Empty,
                s.Password?.Trim() ?? string.Empty,
                NormalizeIdentityPart(s.Uuid),
                s.AlterId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                s.VlessEncryption?.Trim() ?? string.Empty,
                s.Flow?.Trim() ?? string.Empty,
                s.PublicKey?.Trim() ?? string.Empty,
                s.ShortId?.Trim() ?? string.Empty);

        private static string NormalizeIdentityPart(string? value) =>
            value?.Trim().ToLowerInvariant() ?? string.Empty;

        private async Task EditSubscriptionAsync(SubscriptionEntry sub)
        {
            await UpsertSubscriptionAsync(sub);
            TrackKnownSubscription(sub);
            GroupNamesChanged?.Invoke();
            RebuildAll();
        }

        private async Task<bool> DeleteSubscriptionAsync(SubscriptionEntry sub)
        {
            if (IsSubscriptionLocked(sub.Id))
            {
                sub.LastError = L.Subscription_StopFirst_Delete;
                return false;
            }

            var removed = Servers.Where(s => s.SubscriptionId == sub.Id).ToList();
            MutateServersInBatch(() =>
            {
                foreach (var s in removed) Servers.Remove(s);
            }, rebuild: false);

            await RemoveSubscriptionAsync(sub.Id);
            _knownSubscriptions.RemoveAll(item =>
                string.Equals(item.Id, sub.Id, StringComparison.Ordinal));
            GroupNamesChanged?.Invoke();
            RebuildAll();

            if (SelectedServer != null && !Servers.Contains(SelectedServer))
                SelectedServer = Servers.FirstOrDefault();

            await SaveAsync();
            return true;
        }

        private bool IsSubscriptionLocked(string subscriptionId)
        {
            return IsProxyRunning && Servers.Any(s =>
                s.IsActive &&
                string.Equals(s.SubscriptionId, subscriptionId, StringComparison.Ordinal));
        }

        private async Task UpsertSubscriptionAsync(SubscriptionEntry sub)
        {
            await _settingsWriteLock.WaitAsync();
            try
            {
                var settings = await _settings.LoadSettingsAsync();
                settings.Subscriptions ??= [];

                var idx = settings.Subscriptions.FindIndex(s => s.Id == sub.Id);
                var snapshot = CloneForPersistence(sub);
                if (idx >= 0) settings.Subscriptions[idx] = snapshot;
                else          settings.Subscriptions.Add(snapshot);

                await _settings.SaveSettingsAsync(settings);
            }
            finally
            {
                _settingsWriteLock.Release();
            }
        }

        private async Task RemoveSubscriptionAsync(string subId)
        {
            await _settingsWriteLock.WaitAsync();
            try
            {
                var settings = await _settings.LoadSettingsAsync();
                if (settings.Subscriptions == null) return;
                settings.Subscriptions.RemoveAll(s => s.Id == subId);
                if (settings.Subscriptions.Count == 0) settings.Subscriptions = null;
                await _settings.SaveSettingsAsync(settings);
            }
            finally
            {
                _settingsWriteLock.Release();
            }
        }

        private void TrackKnownSubscription(SubscriptionEntry sub)
        {
            var index = _knownSubscriptions.FindIndex(item =>
                string.Equals(item.Id, sub.Id, StringComparison.Ordinal));
            if (index >= 0)
                _knownSubscriptions[index] = sub;
            else
                _knownSubscriptions.Add(sub);
        }

        private static SubscriptionEntry CloneForPersistence(SubscriptionEntry sub) => new()
        {
            Id          = sub.Id,
            Name        = sub.Name,
            Url         = sub.Url,
            LastUpdated = sub.LastUpdated,
            LastError   = sub.LastError,
            Usage       = sub.Usage,
            AutoRefreshIntervalMinutes = sub.AutoRefreshIntervalMinutes,
            LastRefreshAttempt = sub.LastRefreshAttempt,
        };

        // ── Add manual ────────────────────────────────────────────────────────

        [RelayCommand]
        private async Task AddManual()
        {
            var entry = await _dialogs.ShowEditServerDialogAsync(null);
            if (entry == null) return;

            Servers.Add(entry);
            SelectedServer = entry;
            await SaveAsync();
        }

        [RelayCommand]
        private async Task AddChainProxy()
        {
            var entry = await _dialogs.ShowChainProxyDialogAsync(Servers);
            if (entry == null) return;

            Servers.Add(entry);
            SelectedServer = entry;
            await SaveAsync();
        }

        // ── Edit ──────────────────────────────────────────────────────────────

        [RelayCommand]
        private async Task EditServer()
        {
            if (SelectedServer is null) return;
            if (HasMultipleSelectedServers) return;

            if (SelectedServer.IsChain)
            {
                var chainResult = await _dialogs.ShowChainProxyDialogAsync(Servers, SelectedServer);
                if (chainResult == null) return;

                await SaveAsync();
                return;
            }

            // On confirm the dialog mutates and returns this same instance.
            var result = await _dialogs.ShowEditServerDialogAsync(SelectedServer);
            if (result == null) return;

            await SaveAsync();
        }

        // ── Share ─────────────────────────────────────────────────────────────

        [RelayCommand]
        private async Task ShareServer()
        {
            if (SelectedServer is null) return;

            var link = NodeLinkSerializer.ToLink(SelectedServer);
            if (string.IsNullOrEmpty(link))
            {
                await _dialogs.ShowErrorAsync(L.Share_NotSupported, L.Share_NotSupportedMsg);
                return;
            }

            await _dialogs.ShowShareLinkDialogAsync(SelectedServer.Name, link);
        }

        // ── Favorite ─────────────────────────────────────────────────────────

        [RelayCommand]
        private async Task ToggleFavorite()
        {
            if (SelectedServer is null) return;
            var server = SelectedServer;
            var isFavoritesChip = SelectedChip?.Kind == ServerGroupChip.ChipKind.Favorites;
            server.IsFavorite = !server.IsFavorite;
            var justFavorited = server.IsFavorite;

            if (isFavoritesChip && !server.IsFavorite)
            {
                RebuildAll();
                // The current node is no longer in Favorites; select the first node after rebuilding.
                SelectedServer = VisibleServers.FirstOrDefault();
            }
            else
            {
                SyncFavoritesChipPresence(justFavorited);
            }

            await SaveAsync();
        }

        private void SyncFavoritesChipPresence(bool justFavorited)
        {
            var favoritesChip = GroupChips.FirstOrDefault(c => c.Kind == ServerGroupChip.ChipKind.Favorites);
            var hasFavorites = justFavorited || Servers.Any(s => s.IsFavorite);

            if (hasFavorites && favoritesChip == null)
            {
                // RebuildGroupChips always places the All chip at index 0, with Favorites immediately after it.
                GroupChips.Insert(1, new ServerGroupChip
                {
                    Kind        = ServerGroupChip.ChipKind.Favorites,
                    DisplayName = FavoritesName,
                });
            }
            else if (!hasFavorites && favoritesChip != null)
            {
                GroupChips.Remove(favoritesChip);
            }
        }

        // ── Remove ────────────────────────────────────────────────────────────

        [RelayCommand]
        private async Task RemoveServer()
        {
            var selectedServers = GetSelectedServersSnapshot();
            if (selectedServers.Count == 0) return;
            if (IsProxyRunning && selectedServers.Any(s => s.IsActive)) return;

            var isBatchDelete = selectedServers.Count > 1;
            var message = isBatchDelete
                ? Loc.Format("Confirm_DeleteBatchMsg", selectedServers.Count)
                : Loc.Format("Confirm_DeleteMsg", selectedServers[0].Name);

            var confirmed = await _dialogs.ShowConfirmationAsync(
                L.Confirm_DeleteTitle,
                message,
                L.Dialog_Delete,
                L.Dialog_Cancel,
                isDanger: true);
            if (!confirmed) return;

            ServerEntry? nextSelected;
            if (isBatchDelete)
            {
                var firstVisibleIdx = selectedServers
                    .Select(s => VisibleServers.IndexOf(s))
                    .Where(i => i >= 0)
                    .DefaultIfEmpty(0)
                    .Min();

                MutateServersInBatch(() =>
                {
                    foreach (var server in selectedServers)
                        Servers.Remove(server);
                });

                nextSelected = VisibleServers.Count > 0
                    ? VisibleServers[Math.Min(firstVisibleIdx, VisibleServers.Count - 1)]
                    : Servers.FirstOrDefault();
            }
            else
            {
                var toRemove = selectedServers[0];
                var idx      = Servers.IndexOf(toRemove);
                Servers.Remove(toRemove);

                nextSelected = Servers.Count > 0
                    ? Servers[Math.Max(0, idx - 1)]
                    : null;
            }

            SelectedServer = nextSelected;

            await SaveAsync();
        }
    }
}
