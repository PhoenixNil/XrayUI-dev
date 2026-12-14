using System.Collections.Generic;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.ViewModels
{
    /// <summary>
    /// One row of the tray panel's node list. Latency can change during a sweep, so read it
    /// from the server even when a row is first realized after the result arrived.
    /// </summary>
    public sealed partial class TrayNodeItem(ServerEntry server, bool isRunning, bool canRun) : ObservableObject
    {
        /// <summary>Shown in place of the latency on a row that can't be picked. Cached: the item
        /// template reads it on every row realization.</summary>
        public static string UnavailableText { get; } = L.TrayPanel_NodeUnavailable;

        /// <summary>The entry this row stands for, to act on when it is picked.</summary>
        public ServerEntry Server { get; } = server;

        public string Name => Server.Name;

        // The code, coloured in the view by ProtocolToBrushConverter as in the server list.
        public string Protocol => Server.Protocol;

        public string ProtocolText => Server.DisplayProtocol;

        public int? LatencyMs => Server.LatencyMs;

        public string LatencyText => Server.LatencyText;

        /// <summary>False for a chain whose hops no longer resolve: listed, but not pickable.</summary>
        public bool CanRun { get; } = canRun;

        public Visibility FavoriteVisibility => Server.IsFavorite ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The node carrying the live connection.</summary>
        public Visibility RunningVisibility => isRunning ? Visibility.Visible : Visibility.Collapsed;

        // Leave room for the 8 DIP connection dot and its 12 DIP gap.
        public Thickness NameMargin => isRunning ? new Thickness(0, 0, 20, 0) : default;

        public Visibility LatencyVisibility => CanRun && Server.HasLatency ? Visibility.Visible : Visibility.Collapsed;

        public Visibility UnavailableVisibility => CanRun ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>What Narrator reads for the row: name, protocol, latency or why it can't be
        /// picked, and whether it is connected.</summary>
        public string AccessibleName
        {
            get
            {
                List<string> parts = [with(capacity: 4), Name, ProtocolText];
                if (!CanRun) parts.Add(UnavailableText);
                else if (Server.HasLatency) parts.Add(LatencyText);
                if (isRunning) parts.Add(L.TrayPanel_Connected);
                return string.Join(", ", parts);
            }
        }

        internal void NotifyLatencyChanged()
        {
            OnPropertyChanged(nameof(LatencyMs));
            OnPropertyChanged(nameof(LatencyText));
            OnPropertyChanged(nameof(LatencyVisibility));
            OnPropertyChanged(nameof(AccessibleName));
        }
    }
}
