using XrayUI.Models;
using XrayUI.ViewModels;

namespace XrayUI.Tests
{
    public sealed class TrayPanelViewModelTests
    {
        private readonly MainViewModel _main = new();

        private TrayPanelViewModel OpenPicker(int count) =>
            OpenPicker(Enumerable.Range(0, count).Select(i => new ServerEntry { Name = $"Node {i}" }));

        private TrayPanelViewModel OpenPicker(IEnumerable<ServerEntry> servers)
        {
            foreach (var server in servers)
                _main.ServerList.Servers.Add(server);

            _main.ServerList.SelectedServer = _main.ServerList.Servers[0];
            var panel = new TrayPanelViewModel(_main, () => { }, () => { });
            panel.OpenNodePickerCommand.Execute(null);
            return panel;
        }

        [Fact]
        public void Search_ReusesRowsInRankOrderAndRestoresSelectionWhenCleared()
        {
            _main.RecentServerIds = ["5", "3"];
            using var panel = OpenPicker([
                new() { Id = "1", Name = "Japan Tokyo" },
                new() { Id = "2", Name = "HK Kowloon", IsFavorite = true },
                new() { Id = "3", Name = "US West" },
                new() { Id = "4", Name = "hk Central" },
                new() { Id = "5", Name = "HK Lantau" },
                new() { Id = "6", Name = string.Empty },
            ]);
            var all = panel.PickerItems;
            Assert.Same(all[0], panel.PickerSelectedItem);

            Assert.True(panel.StartNodeSearch("  hk "));
            Assert.Null(panel.PickerSelectedItem);
            Assert.Equal(["5", "2", "4"], panel.PickerItems.Select(row => row.Server.Id));
            Assert.Same(all[1], panel.PickerItems[0]);

            panel.NodeSearchQuery = "japan";
            Assert.Same(all[0], Assert.Single(panel.PickerItems));
            Assert.Same(all[0], panel.PickerSelectedItem);
            panel.CloseNodeSearch();
            Assert.Same(all, panel.PickerItems);
            Assert.Same(all[0], panel.PickerSelectedItem);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void BlankQuery_IncludesUnnamedNodes(string? query)
        {
            using var panel = OpenPicker([new() { Name = string.Empty }, new() { Name = "Backup" }]);
            panel.NodeSearchQuery = "b";
            Assert.Equal("Backup", Assert.Single(panel.PickerItems).Name);
            panel.NodeSearchQuery = query!;
            Assert.Equal(2, panel.PickerItems.Count);
            Assert.Equal(string.Empty, panel.PickerItems[0].Name);
        }

        [Fact]
        public void SelectFirstMatch_SkipsUnavailableChainsAndClearsSearch()
        {
            using var panel = OpenPicker([
                new() { Name = "Current" },
                new() { Name = "HK Chain", Protocol = "chain" },
                new() { Name = "HK One" },
                new() { Name = "HK Two" },
                new() { Name = "Tokyo" },
                new() { Name = "Seoul" },
            ]);
            Assert.True(panel.StartNodeSearch("hk"));

            panel.SelectFirstMatch();

            Assert.Equal("HK One", _main.ServerList.SelectedServer?.Name);
            Assert.False(panel.IsNodePickerOpen);
            Assert.False(panel.IsNodeSearchOpen);
            Assert.Empty(panel.NodeSearchQuery);
        }

        [Fact]
        public void DelayedSelection_AfterClosingPickerDoesNotChangeServer()
        {
            using var panel = OpenPicker(2);
            var original = _main.ServerList.SelectedServer;
            var pending = panel.PickerItems[1];

            panel.CloseNodePickerCommand.Execute(null);
            panel.SelectNode(pending);

            Assert.Same(original, _main.ServerList.SelectedServer);
            Assert.Empty(panel.PickerItems);
            panel.OpenNodePickerCommand.Execute(null);
            Assert.Same(original, panel.PickerSelectedItem?.Server);
            Assert.Equal(2, panel.PickerItems.Count);
        }

        [Fact]
        public void ServerBurst_ResizesOnceAndShowsSearchOnlyAboveFive()
        {
            using var panel = OpenPicker(1);
            var servers = _main.ServerList.Servers;
            var sizes = new List<double>();
            panel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(panel.PickerVisibleRows))
                    sizes.Add(panel.PickerVisibleRows);
            };
            Assert.Equal(1, panel.PickerVisibleRows);
            Assert.Equal(Visibility.Collapsed, panel.SearchButtonVisibility);

            for (var i = 1; i < 7; i++) servers.Add(new ServerEntry());
            panel.DrainDispatcher();
            Assert.Equal(7, panel.PickerItems.Count);
            Assert.Equal(Visibility.Visible, panel.SearchButtonVisibility);
            Assert.Equal([5.5], sizes);

            servers.RemoveAt(6);
            panel.DrainDispatcher();
            Assert.Equal([5.5], sizes);
            servers.RemoveAt(5);
            panel.DrainDispatcher();
            Assert.Equal([5.5, 5], sizes);
            Assert.Equal(Visibility.Collapsed, panel.SearchButtonVisibility);
        }

        [Fact]
        public void RefreshDuringSearch_PreservesQueryAndSizesByTotalCount()
        {
            using var panel = OpenPicker(6);
            Assert.True(panel.StartNodeSearch("new"));
            Assert.Empty(panel.PickerItems);
            Assert.Equal(5.5, panel.PickerVisibleRows);

            var servers = _main.ServerList.Servers;
            servers.Clear();
            servers.Add(new ServerEntry { Name = "New York" });
            servers.Add(new ServerEntry { Name = "Tokyo" });
            panel.DrainDispatcher();
            Assert.True(panel.IsNodeSearchOpen);
            Assert.Equal("new", panel.NodeSearchQuery);
            Assert.Equal(2, panel.PickerVisibleRows);
            Assert.Equal("New York", Assert.Single(panel.PickerItems).Name);
            Assert.True(panel.StartNodeSearch(" x"));
            Assert.Empty(panel.PickerItems);

            panel.CloseNodeSearch();
            Assert.Equal(2, panel.PickerItems.Count);
            Assert.Equal(Visibility.Collapsed, panel.SearchButtonVisibility);
            Assert.False(panel.StartNodeSearch("a"));
        }

        [Fact]
        public void RemovingAllNodes_ClosesPickerAndClearsSearch()
        {
            using var panel = OpenPicker(6);
            panel.StartNodeSearch("1");
            _main.ServerList.Servers.Clear();
            panel.DrainDispatcher();

            Assert.False(panel.IsNodePickerOpen);
            Assert.False(panel.IsNodeSearchOpen);
            Assert.Empty(panel.NodeSearchQuery);
            Assert.False(panel.OpenNodePickerCommand.CanExecute(null));
        }

        [Fact]
        public void LatencyChanges_ReadLatestResultWithoutReplacingRowsOrSelection()
        {
            using var panel = OpenPicker(2);
            var items = panel.PickerItems;
            var selected = panel.PickerSelectedItem;
            var row = items[1];
            Assert.Equal(Visibility.Collapsed, row.LatencyVisibility);

            // A result may arrive before the virtualized row is brought into view.
            row.Server.LatencyMs = 186;
            Assert.Equal(186, row.LatencyMs);
            Assert.Equal(Visibility.Visible, row.LatencyVisibility);
            Assert.Contains("186", row.LatencyText);
            Assert.Contains(row.LatencyText, row.AccessibleName);

            // A realized container forwards the server's latency change to its row bindings.
            var updates = new List<string?>();
            row.PropertyChanged += (_, args) => updates.Add(args.PropertyName);
            row.Server.LatencyMs = -1;
            row.NotifyLatencyChanged();
            Assert.Contains(nameof(row.LatencyMs), updates);
            Assert.Contains(nameof(row.LatencyText), updates);
            Assert.Contains(nameof(row.LatencyVisibility), updates);
            Assert.Contains(nameof(row.AccessibleName), updates);
            Assert.Contains("Timeout", row.AccessibleName);
            row.Server.LatencyMs = null;
            Assert.Equal(Visibility.Collapsed, row.LatencyVisibility);
            Assert.DoesNotContain("Timeout", row.AccessibleName);

            panel.DrainDispatcher();
            Assert.Same(items, panel.PickerItems);
            Assert.Same(selected, panel.PickerSelectedItem);
        }

        [Fact]
        public void UnavailableRow_KeepsItsExplanationWhenALatencyArrives()
        {
            var server = new ServerEntry { Name = "Missing hop", Protocol = "chain" };
            var row = new TrayNodeItem(server, isRunning: false, canRun: false);
            var description = row.AccessibleName;

            server.LatencyMs = 186;

            Assert.Equal(Visibility.Collapsed, row.LatencyVisibility);
            Assert.Equal(Visibility.Visible, row.UnavailableVisibility);
            Assert.Equal(description, row.AccessibleName);
            Assert.Contains(TrayNodeItem.UnavailableText, row.AccessibleName);
        }
    }
}
