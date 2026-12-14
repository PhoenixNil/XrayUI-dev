using System;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace XrayUI.Services
{
    public sealed class PingProbeService
    {
        public async Task<LatencyProbeResult> ProbeAsync(
            string host,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(host))
                return new() { Status = LatencyProbeStatus.Failed };

            using var ping = new Ping();

            try
            {
                await using var registration = cancellationToken.Register(ping.SendAsyncCancel);
                var reply = await ping.SendPingAsync(host, (int)Math.Ceiling(timeout.TotalMilliseconds));

                return reply.Status switch
                {
                    IPStatus.Success => new()
                    {
                        Status = LatencyProbeStatus.Success,
                        Milliseconds = (int)Math.Round((double)reply.RoundtripTime)
                    },
                    IPStatus.TimedOut => new() { Status = LatencyProbeStatus.Timeout },
                    _ => new() { Status = LatencyProbeStatus.Failed },
                };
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
