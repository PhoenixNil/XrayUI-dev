using System.Collections.Specialized;
using System.ComponentModel;
using XrayUI.Models;
using XrayUI.ViewModels;

namespace XrayUI.Tests
{
    public class ServerListSelectionTests
    {
        private readonly ServerListViewModel _list = new();
        private readonly ServerEntry _first = new();
        private readonly ServerEntry _second = new();
        private readonly List<ServerEntry?> _changes = new();
        private ServerEntry? _listItem;
        private int _resets;

        public ServerListSelectionTests()
        {
            _list.ReplaceVisibleServers([_first, _second]);
            _listItem = _list.SelectedServer = _second;

            // Model the TwoWay ListView binding and the detail pane's subscription.
            _list.VisibleServers.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Reset) return;
                _resets++;
                _listItem = _list.ListSelection = null;
            };
            _list.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(_list.SelectedServer))
                    _changes.Add(_list.SelectedServer);
                if (e.PropertyName == nameof(_list.ListSelection))
                    _listItem = _list.ListSelection;
            };
        }

        [Fact]
        public void FilterRestoreAndSort_KeepSelectionWithoutRestartingDetailProbe()
        {
            _list.ReplaceVisibleServers([_second]);
            Assert.Same(_second, _listItem);
            _list.ReplaceVisibleServers([_first, _second]);
            _list.ReplaceVisibleServers([_second, _first]);

            Assert.Same(_second, _listItem);
            Assert.Same(_second, _list.SelectedServer);
            Assert.Empty(_changes);
        }

        [Fact]
        public void FilterAndClear_ReuseOneCollectionAndResetOnlyWhenRowsChange()
        {
            var original = _list.VisibleServers;
            _list.ReplaceVisibleServers([_second]);
            Assert.Same(original, _list.VisibleServers);
            Assert.Same(_second, Assert.Single(original));
            Assert.Equal(1, _resets);

            _list.ReplaceVisibleServers([_second]);
            Assert.Equal(1, _resets);

            _list.ReplaceVisibleServers([_first, _second]);

            Assert.Same(original, _list.VisibleServers);
            Assert.Equal(new[] { _first, _second }, original);
            Assert.Same(_second, _listItem);
            Assert.Equal(2, _resets);
            Assert.Empty(_changes);
        }

        [Fact]
        public void SelectSearchResult_SurvivesClearingWithoutASecondSelectionChange()
        {
            var third = new ServerEntry();
            _list.ReplaceVisibleServers([_first, _second, third]);
            _list.ReplaceVisibleServers([_first, _second]);
            _list.ListSelection = _first;
            _list.ReplaceVisibleServers([_first, _second, third]);

            Assert.Same(_first, Assert.Single(_changes));
            Assert.Same(_first, _listItem);
        }

        [Fact]
        public void ClearSearch_IncludesNodesReplacedWhileFiltered()
        {
            var replacement = new ServerEntry { Id = _first.Id };
            _list.ReplaceVisibleServers([_second]);
            _list.ReplaceVisibleServers([_second, replacement]);

            Assert.Equal(2, _resets);
            Assert.Same(replacement, _list.VisibleServers[1]);
            Assert.Same(_second, _listItem);
            Assert.Empty(_changes);
        }

        [Fact]
        public void RepeatedEmptyResults_ClearSelectionAndResetOnlyOnce()
        {
            _list.ReplaceVisibleServers([]);
            _list.ReplaceVisibleServers([]);
            Assert.Equal(1, _resets);
            Assert.Empty(_list.VisibleServers);
            Assert.Null(_list.SelectedServer);

            _list.ReplaceVisibleServers([_first, _second]);
            Assert.Null(Assert.Single(_changes));
            Assert.Null(_listItem);
            Assert.Equal(2, _resets);
        }

        [Fact]
        public void UnchangedRows_DoNotResetTheList()
        {
            _list.ReplaceVisibleServers([_first, _second]);

            Assert.Equal(0, _resets);
            Assert.Empty(_changes);
        }

        [Fact]
        public void LargeRefresh_PublishesOneResetWithTheCompleteList()
        {
            var next = Enumerable.Range(0, 1000).Select(_ => new ServerEntry()).ToArray();
            var properties = new List<string?>();
            ((INotifyPropertyChanged)_list.VisibleServers).PropertyChanged += (_, e) => properties.Add(e.PropertyName);
            _list.VisibleServers.CollectionChanged += (_, e) =>
            {
                Assert.Equal(NotifyCollectionChangedAction.Reset, e.Action);
                Assert.Equal(next, _list.VisibleServers);
            };

            _list.ReplaceVisibleServers(next);

            Assert.Equal(1, _resets);
            Assert.Contains("Count", properties);
            Assert.Contains("Item[]", properties);
            Assert.Null(Assert.Single(_changes));
        }

        [Fact]
        public void Reorder_RaisesMoveAndKeepsTheSelectedInstance()
        {
            var actions = new List<NotifyCollectionChangedAction>();
            _list.VisibleServers.CollectionChanged += (_, e) => actions.Add(e.Action);

            _list.VisibleServers.Move(1, 0);
            _list.ReplaceVisibleServers([_second, _first]);

            Assert.Equal(NotifyCollectionChangedAction.Move, Assert.Single(actions));
            Assert.Same(_second, _list.VisibleServers[0]);
            Assert.Same(_second, _listItem);
            Assert.Empty(_changes);
        }

        [Fact]
        public void FilterOutSelection_ClearsOnceAndDoesNotReselectOnRestore()
        {
            _list.ReplaceVisibleServers([_first]);
            _list.ReplaceVisibleServers([_first, _second]);

            Assert.Null(Assert.Single(_changes));
            Assert.Null(_listItem);
            Assert.Null(_list.SelectedServer);
        }

        [Fact]
        public void ReplacementWithSameId_UpdatesTheDetailInstance()
        {
            var replacement = new ServerEntry { Id = _second.Id };
            _list.ReplaceVisibleServers([_first, replacement]);
            _list.SelectedServer = replacement;

            Assert.Same(replacement, _listItem);
            Assert.Same(replacement, _list.VisibleServers[1]);
            Assert.Same(replacement, Assert.Single(_changes.OfType<ServerEntry>()));
        }

        [Fact]
        public void UserSelectionAfterReset_PropagatesExactlyOnce()
        {
            _list.ReplaceVisibleServers([_second, _first]);
            _list.ListSelection = _first;
            _list.ListSelection = _first;

            Assert.Same(_first, Assert.Single(_changes));
            _list.ListSelection = null;
            Assert.Null(_list.SelectedServer);
        }
    }
}
