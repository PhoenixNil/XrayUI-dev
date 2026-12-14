using System;
using System.Collections.Generic;
using System.Linq;
using XrayUI.Models;

namespace XrayUI.Services
{
    public static class TrayNodePickerOrder
    {
        /// <summary>Current node, then recent connections, then favourites and remaining nodes
        /// in server list order. Distinct entries may share an ID.</summary>
        public static IEnumerable<ServerEntry> Order(
            IReadOnlyList<ServerEntry> servers, ServerEntry? current, IReadOnlyList<string> recentIds)
        {
            List<ServerEntry> priority = [with(capacity: recentIds.Count + 1)];
            if (current is not null && servers.Contains(current))
                priority.Add(current);

            // RecentConnectionHistory holds at most five IDs. Avoid indexing the entire list.
            foreach (var id in recentIds)
            {
                if (servers.FirstOrDefault(server => server.Id == id) is { } recent)
                    priority.Add(recent);
            }

            return priority.Concat(servers.Where(server => server.IsFavorite))
                .Concat(servers)
                .Distinct<ServerEntry>(ReferenceEqualityComparer.Instance);
        }
    }
}
