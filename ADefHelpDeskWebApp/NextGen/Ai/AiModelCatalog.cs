#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    /// <summary>The models of a connection. Without models, the message says why; the name can then still be typed.</summary>
    public sealed record AiModelList(IReadOnlyList<string> Models, string Message = "");

    /// <summary>
    /// Asks the AI provider which models a key can use, for the list on the settings page.
    /// A list that loaded is kept for a day. The key itself is never kept or logged.
    /// </summary>
    public sealed class AiModelCatalog
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

        // Models that cannot hold a conversation
        private static readonly string[] NotForChat =
            { "embedding", "whisper", "tts", "audio", "transcribe", "realtime", "image", "dall-e", "moderation", "sora", "veo-", "banana", "lyria", "genie", "-live", "aqa" };

        private readonly HttpClient _http;
        private readonly TimeProvider _time;
        private readonly ConcurrentDictionary<string, (DateTimeOffset Stored, AiModelList List)> _lists = new();

        public AiModelCatalog() : this(null, null) { }

        /// <summary>Tests pass a handler, so that no real provider is ever called.</summary>
        public AiModelCatalog(HttpMessageHandler? handler, TimeProvider? time = null)
        {
            // No redirects: the key must not travel to another address
            _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
            _time = time ?? TimeProvider.System;
        }

        public async Task<AiModelList> ListAsync(string provider, string endpoint, string apiKey, bool refresh, CancellationToken ct = default)
        {
            endpoint = provider == AiOptions.Anthropic ? "" : (endpoint ?? "").Trim().TrimEnd('/');
            apiKey = (apiKey ?? "").Trim();

            if (apiKey.Length == 0)
            {
                return Problem("Enter the API key to list the models.");
            }

            if (provider == AiOptions.AzureOpenAI && endpoint.Length == 0)
            {
                return Problem("Enter the endpoint to list the deployments.");
            }

            if (endpoint.Length > 0 && !IsAllowed(provider, endpoint))
            {
                return Problem("The endpoint must be an https address.");
            }

            string cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", provider, endpoint, apiKey))));

            if (!refresh && _lists.TryGetValue(cacheKey, out var kept) && _time.GetUtcNow() - kept.Stored < Lifetime)
            {
                return kept.List;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            AiModelList list;

            try
            {
                list = await LoadAsync(provider, endpoint, apiKey, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                list = Problem("The provider did not answer in time.");
            }
            catch (HttpRequestException)
            {
                list = Problem("The provider could not be reached.");
            }
            catch (JsonException)
            {
                list = Problem("The provider did not send a list of models.");
            }

            if (list.Models.Count > 0)
            {
                _lists[cacheKey] = (_time.GetUtcNow(), list);
            }
            else
            {
                _lists.TryRemove(cacheKey, out _);
            }

            return list;
        }

        private static AiModelList Problem(string message) => new(Array.Empty<string>(), message);

        // The same rule as for the chat client
        private static bool IsAllowed(string provider, string endpoint) =>
            Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (provider == AiOptions.OpenAI && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

        private async Task<AiModelList> LoadAsync(string provider, string endpoint, string apiKey, CancellationToken ct)
        {
            switch (provider)
            {
                case AiOptions.Anthropic:
                    // Newest first, as the provider sends them
                    return await GetAsync("https://api.anthropic.com/v1/models?limit=1000", ids => ids, ct,
                        ("x-api-key", apiKey), ("anthropic-version", "2023-06-01"));

                case AiOptions.OpenAI:
                    bool official = endpoint.Length == 0 || new Uri(endpoint).Host == "api.openai.com";
                    return await GetAsync((endpoint.Length == 0 ? "https://api.openai.com/v1" : endpoint) + "/models",
                        ids => ForChat(ids, official), ct, ("Authorization", "Bearer " + apiKey));

                case AiOptions.AzureOpenAI:
                    // The app needs deployment names. Only this version of the address lists them.
                    return await GetAsync(endpoint + "/openai/deployments?api-version=2023-03-15-preview",
                        ids => ids.Order(StringComparer.OrdinalIgnoreCase), ct, ("api-key", apiKey));

                default:
                    return Problem("Choose a provider first.");
            }
        }

        private async Task<AiModelList> GetAsync(string url, Func<IReadOnlyList<string>, IEnumerable<string>> choose, CancellationToken ct, params (string Name, string Value)[] headers)
        {
            for (int attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);

                foreach (var (name, value) in headers)
                {
                    // A key with a line break or a space inside would throw here
                    if (!request.Headers.TryAddWithoutValidation(name, value) || value.Any(char.IsControl))
                    {
                        return Problem("The API key has characters that are not allowed.");
                    }
                }

                using var response = await _http.SendAsync(request, ct);

                if ((int)response.StatusCode >= 500 && attempt == 1)
                {
                    continue;
                }

                string body = await response.Content.ReadAsStringAsync(ct);

                // Google answers a wrong key with 400
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    || (!response.IsSuccessStatusCode && body.Contains("valid API key", StringComparison.OrdinalIgnoreCase)))
                {
                    return Problem("The provider refused the API key.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    return Problem($"The provider did not list its models (HTTP {(int)response.StatusCode}).");
                }

                var models = choose(Ids(body)).Distinct(StringComparer.Ordinal).ToList();
                return models.Count > 0 ? new AiModelList(models) : Problem("The provider lists no models for this key.");
            }
        }

        private static List<string> Ids(string body)
        {
            using var document = JsonDocument.Parse(body);
            var ids = new List<string>();

            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("No list of models.");
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    string value = id.GetString()!;

                    // Google puts "models/" before each name, and accepts the name without it
                    ids.Add(value.StartsWith("models/", StringComparison.Ordinal) ? value.Substring(7) : value);
                }
            }

            return ids;
        }

        private static IEnumerable<string> ForChat(IReadOnlyList<string> ids, bool official)
        {
            var chat = ids.Where(id => !NotForChat.Any(x => id.Contains(x, StringComparison.OrdinalIgnoreCase)));

            if (official)
            {
                chat = chat.Where(id => !id.Contains("instruct")
                    && (id.StartsWith("gpt-") || id.StartsWith("chatgpt-") || (id.Length > 1 && id[0] == 'o' && char.IsDigit(id[1]))));
            }

            // New kinds of names must not empty the list: then show everything
            var found = chat.ToList();
            return (found.Count > 0 ? found : ids).OrderDescending(StringComparer.Ordinal);
        }
    }
}
