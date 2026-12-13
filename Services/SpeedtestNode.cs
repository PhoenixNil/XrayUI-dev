using XrayUI.Models;

namespace XrayUI.Services
{
    /// <summary>
    /// Server is the original row, used only to deliver results. Exit and ChainEntry
    /// hold detached connection settings for the worker, including any core retries.
    /// </summary>
    public readonly record struct SpeedtestNode(ServerEntry Server, int Port, ServerEntry Exit, ServerEntry? ChainEntry)
    {
        internal static SpeedtestNode Capture(ServerEntry server, ServerEntry exit, ServerEntry? chainEntry)
        {
            // Port zero is replaced on the worker before building the config.
            return new SpeedtestNode(server, 0, Snapshot(exit), chainEntry is null ? null : Snapshot(chainEntry));
        }

        private static ServerEntry Snapshot(ServerEntry source)
        {
            var snapshot = new ServerEntry();
            snapshot.CopyConfigFrom(source);
            return snapshot;
        }
    }
}
