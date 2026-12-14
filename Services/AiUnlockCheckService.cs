using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace XrayUI.Services
{
    /// <summary>
    /// Result of an AI API reachability check.
    /// </summary>
    public enum AiUnlockStatus
    {
        /// <summary>Not yet checked.</summary>
        Unknown,
        /// <summary>API endpoint is reachable (unlocked).</summary>
        Unlocked,
        /// <summary>API endpoint is blocked or unreachable.</summary>
        Blocked
    }

    /// <summary>Checks AI service availability through the local HTTP proxy.</summary>
    public sealed class AiUnlockCheckService
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public Task<AiUnlockStatus> CheckOpenAiAsync(int httpProxyPort, CancellationToken ct = default) =>
            CheckAsync(httpProxyPort, ct, static async (client, token) =>
            {
                using var response = await client.GetAsync("https://api.openai.com/", token);
                var body = await response.Content.ReadAsStringAsync(token);
                // The region error can also arrive in a 200 response.
                return response.StatusCode != HttpStatusCode.Forbidden
                    && !body.Contains("unsupported_country_region_territory", StringComparison.OrdinalIgnoreCase);
            });

        public Task<AiUnlockStatus> CheckClaudeAsync(int httpProxyPort, CancellationToken ct = default) =>
            CheckAsync(httpProxyPort, ct, static async (client, token) =>
            {
                using var response = await client.GetAsync(
                    "https://api.anthropic.com/v1/messages", HttpCompletionOption.ResponseHeadersRead, token);

                // A rejected unauthenticated GET also proves that the API is reachable.
                return (int)response.StatusCode is >= 200 and < 400 or 400 or 401 or 405;
            });

        public Task<AiUnlockStatus> CheckGeminiAsync(int httpProxyPort, CancellationToken ct = default) =>
            CheckAsync(httpProxyPort, ct, static async (client, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "https://gemini.google.com/_/BardChatUi/data/batchexecute?rpcids=K4WWud");
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                KeyValuePair<string, string>[] form = [new("f.req", """[[["K4WWud","[[1],[\"en-US\"]]",null,"generic"]]]""")];
                request.Content = new FormUrlEncodedContent(form);

                using var response = await client.SendAsync(request, token);
                return response.IsSuccessStatusCode
                    && GeminiResponse.IsAvailable(await response.Content.ReadAsStringAsync(token));
            });

        private static async Task<AiUnlockStatus> CheckAsync(
            int httpProxyPort, CancellationToken ct, Func<HttpClient, CancellationToken, Task<bool>> probe)
        {
            try
            {
                using var client = new HttpClient(new HttpClientHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{httpProxyPort}"),
                    UseProxy = true
                }) { Timeout = Timeout };
                return await probe(client, ct) ? AiUnlockStatus.Unlocked : AiUnlockStatus.Blocked;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Timeouts, connection errors and malformed responses all count as blocked.
                return AiUnlockStatus.Blocked;
            }
        }
    }
}
