using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using XrayUI.Models;

namespace XrayUI.ViewModels
{
    // Keep this type partial for the WinRT projection used by ListView in Native AOT.
    // Only a full refresh is batched. Drag reordering still raises normal move events.
    internal sealed partial class ServerListRows : ObservableCollection<ServerEntry>
    {
        internal void ReplaceAll(IReadOnlyList<ServerEntry> rows)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows)
                Items.Add(row);

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
