using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using XrayUI.Models;

namespace XrayUI.ViewModels
{
    public sealed partial class ServerListViewModel : ObservableObject
    {
        private readonly ServerListRows _rows = new();

        public ObservableCollection<ServerEntry> VisibleServers => _rows;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ListSelection))]
        public partial ServerEntry? SelectedServer { get; set; }

        internal bool IsUpdatingVisibleServers { get; private set; }

        // ListView writes null through its TwoWay binding when the collection resets.
        // Keep that transient value out of the detail pane and selection persistence.
        public ServerEntry? ListSelection
        {
            get => SelectedServer;
            set
            {
                if (!IsUpdatingVisibleServers)
                    SelectedServer = value;
            }
        }

        internal void ReplaceVisibleServers(IEnumerable<ServerEntry> ordered)
        {
            // The unfiltered, unsorted source is already a list. Materialize lazy
            // queries only once so checking for unchanged rows never repeats a sort.
            var next = ordered as IReadOnlyList<ServerEntry> ?? ordered.ToArray();
            if (_rows.SequenceEqual(next)) return;

            IsUpdatingVisibleServers = true;
            try
            {
                _rows.ReplaceAll(next);
            }
            finally
            {
                IsUpdatingVisibleServers = false;
            }

            if (SelectedServer is null) return;

            // Reassert only the UI binding when the same instance survived. A new
            // instance with the same ID must still go through a real selection change.
            if (_rows.Contains(SelectedServer))
                OnPropertyChanged(nameof(ListSelection));
            else
                SelectedServer = null;
        }
    }
}
