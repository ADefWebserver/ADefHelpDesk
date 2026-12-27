#nullable enable
using Anthropic;
using Azure.AI.OpenAI;
using Microsoft.Extensions.AI;
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    public sealed record AiTestResult(bool Ok, string Message);

    public interface IAiClientProvider
    {
        /// <summary>A chat client for the saved connection. Throws when the connection is not complete.</summary>
        Task<IChatClient> GetAsync(CancellationToken ct = default);
        /// <summary>Connects, makes the model call a tool, and reads the result back.</summary>
        Task<AiTestResult> TestAsync(AiOptions options, CancellationToken ct = default);
        /// <summary>Provider and model of the saved connection, for the AI log.</summary>
        Task<(string Provider, string Model)> DescribeAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Builds Microsoft.Extensions.AI chat clients for OpenAI, Azure OpenAI and Anthropic.
    /// </summary>
    public sealed class AiClientProvider : IAiClientProvider
    {
        /// <summary>
        /// One shared HttpClient, made outside IHttpClientFactory on purpose: the standard
        /// resilience policy there (timeout and retries) would cut AI calls short.
        /// Each call is limited by its own cancellation token instead.
        /// </summary>
        private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        { Timeout = TimeSpan.FromMinutes(5) };

        private readonly NextGenSettings _settings;
        private readonly Func<AiOptions, IChatClient>? _factory;
        private readonly object _gate = new();
        private string? _cachedFingerprint;
        private IChatClient? _cachedClient;

        public AiClientProvider(NextGenSettings settings) : this(settings, null) { }

        /// <summary>Tests pass a factory, so that no real provider is ever called.</summary>
        public AiClientProvider(NextGenSettings settings, Func<AiOptions, IChatClient>? factory)
        {
            _settings = settings;
            _factory = factory;
        }

        public async Task<IChatClient> GetAsync(CancellationToken ct = default)
        {
            var options = (await _settings.GetAsync(ct)).Ai;

            if (!options.IsComplete)
            {
                throw new InvalidOperationException("The AI connection is not set up.");
            }

            string fingerprint = options.Fingerprint();

            lock (_gate)
            {
                if (_cachedClient == null || _cachedFingerprint != fingerprint)
                {
                    _cachedClient = Create(options);
                    _cachedFingerprint = fingerprint;
                }

                return _cachedClient;
            }
        }

        public async Task<(string Provider, string Model)> DescribeAsync(CancellationToken ct = default)
        {
            var options = (await _settings.GetAsync(ct)).Ai;
            return (options.Provider, options.Model);
        }

        private IChatClient Create(AiOptions options)
        {
            if (_factory != null)
            {
                return _factory(options);
            }

            switch (options.Provider)
            {
                case AiOptions.Anthropic:
                    // The official SDK has its own IChatClient; no adapter is needed.
                    // Thinking models spend output tokens on reasoning, so the limit is generous.
                    return new AnthropicClient { ApiKey = options.ApiKey, HttpClient = SharedHttp, MaxRetries = 1 }
                        .AsIChatClient(options.Model, defaultMaxOutputTokens: 16000);

                case AiOptions.OpenAI:
                    var openAiOptions = new OpenAI.OpenAIClientOptions
                    {
                        Transport = new HttpClientPipelineTransport(SharedHttp),
                        RetryPolicy = new ClientRetryPolicy(1),
                        NetworkTimeout = TimeSpan.FromMinutes(3),
                    };

                    // Optional: another service that speaks the OpenAI API
                    if (!string.IsNullOrWhiteSpace(options.Endpoint))
                    {
                        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var compatible)
                            || !(compatible.Scheme == Uri.UriSchemeHttps || (compatible.Scheme == Uri.UriSchemeHttp && compatible.IsLoopback)))
                        {
                            throw new InvalidOperationException("The endpoint must be an https address (http is allowed for localhost only).");
                        }

                        openAiOptions.Endpoint = compatible;

                        // Some compatible services add their own data to tool calls and need it sent back
                        openAiOptions.AddPolicy(new ToolCallExtrasPolicy(), PipelinePosition.PerCall);
                    }

                    return new OpenAI.Chat.ChatClient(options.Model, new ApiKeyCredential(options.ApiKey), openAiOptions).AsIChatClient();

                case AiOptions.AzureOpenAI:
                    if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
                    {
                        throw new InvalidOperationException("The Azure OpenAI endpoint must be an https address.");
                    }

                    // For Azure the model is the deployment name
                    return new AzureOpenAIClient(endpoint, new ApiKeyCredential(options.ApiKey),
                        new AzureOpenAIClientOptions
                        {
                            Transport = new HttpClientPipelineTransport(SharedHttp),
                            RetryPolicy = new ClientRetryPolicy(1),
                            NetworkTimeout = TimeSpan.FromMinutes(3),
                        }).GetChatClient(options.Model).AsIChatClient();

                default:
                    throw new InvalidOperationException("Unknown AI provider: " + options.Provider);
            }
        }

        public async Task<AiTestResult> TestAsync(AiOptions options, CancellationToken ct = default)
        {
            if (!options.IsComplete)
            {
                return new AiTestResult(false, "Choose a provider, a model and a key first" + (options.Provider == AiOptions.AzureOpenAI ? ", and the endpoint." : "."));
            }

            // The model must call this tool and repeat what it returns. That proves the
            // connection, tool calling, and reading a tool result, which the help desk needs.
            string secret = "ADHD-" + Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
            bool called = false;

            var tool = AIFunctionFactory.Create(() =>
            {
                called = true;
                return secret;
            }, "get_test_code", "Returns the test code. Takes no arguments.");

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(90));

                IChatClient client = Create(options);

                var result = await AiToolLoop.RunAsync(client,
                    new List<ChatMessage>
                    {
                        new(ChatRole.System, "You are a connection test. Follow the instruction exactly."),
                        new(ChatRole.User, "Call the get_test_code tool, then reply with only the code it returned."),
                    },
                    new List<AIFunction> { tool }, maxRounds: 3, maxOutputTokens: 4000, onToolCall: null, timeout.Token);

                if (!called)
                {
                    return new AiTestResult(false, "The model answered but did not call the test tool. Choose a model that supports tool calling.");
                }

                if (!result.Text.Contains(secret, StringComparison.OrdinalIgnoreCase))
                {
                    return new AiTestResult(false, "The model called the test tool but did not read its result back.");
                }

                return new AiTestResult(true, "The connection works: the model answered, called a tool and read its result.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new AiTestResult(false, "The AI provider did not answer within 90 seconds.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new AiTestResult(false, "The test failed: " + AiErrors.Describe(ex));
            }
        }
    }

    public static class AiErrors
    {
        /// <summary>A short message for the administrator. It never contains the key.</summary>
        public static string Describe(Exception ex)
        {
            string message = ex.GetBaseException().Message ?? "";
            message = message.ReplaceLineEndings(" ");
            return message.Length > 300 ? message.Substring(0, 300) + "..." : message;
        }
    }
}
