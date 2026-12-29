using System.Net;
using System.Net.Sockets;

namespace XrayUI.Helpers
{
    public static class LoopbackPort
    {
        /// <summary>
        /// A free loopback TCP port, picked by the OS (bind to port 0). Something else could still take
        /// it before xray binds it; that race is tiny and accepted.
        /// </summary>
        public static int PickFree()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
    }
}
