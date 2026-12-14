using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace XrayUI.Services
{
    public sealed class TcpConnectProbeService
    {
        public async Task<LatencyProbeResult> ProbeAsync(
            string host,
            int port,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
                return new() { Status = LatencyProbeStatus.Failed };

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutCts.Token);
            using var client = new TcpClient();
            var stopwatch = Stopwatch.StartNew();

            try
            {
                await client.ConnectAsync(host, port, linkedCts.Token);
                stopwatch.Stop();

                return new()
                {
                    Status = LatencyProbeStatus.Success,
                    Milliseconds = (int)Math.Round(stopwatch.Elapsed.TotalMilliseconds)
                };
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new() { Status = LatencyProbeStatus.Timeout };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return new() { Status = LatencyProbeStatus.Failed };
            }
        }
    }
}
