using System.Net;
using System.Text;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>The list of models on the settings page.</summary>
public class AiModelCatalogTests
{
    internal sealed class Provider : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => Json("model-a");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Answer(request));
        }

        public static HttpResponseMessage Json(params string[] ids) =>
            Text(HttpStatusCode.OK, "{\"data\":[" + string.Join(",", ids.Select(x => $"{{\"id\":\"{x}\"}}")) + "]}");

        public static HttpResponseMessage Text(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Each_provider_is_asked_at_its_own_address_with_the_key_in_a_header()
    {
        var provider = new Provider();
        var catalog = new AiModelCatalog(provider);

        async Task<HttpRequestMessage> AskAsync(string name, string endpoint)
        {
            Assert.Equal(new[] { "model-a" }, (await catalog.ListAsync(name, endpoint, " key-1 ", false)).Models);
            var request = provider.Requests.Last();
            Assert.DoesNotContain("key-1", request.RequestUri!.ToString());
            return request;
        }

        // An endpoint left over from another provider is not used for Anthropic
        var anthropic = await AskAsync(AiOptions.Anthropic, "https://old.example.test");
        Assert.Equal("api.anthropic.com", anthropic.RequestUri!.Host);
        Assert.Equal("key-1", anthropic.Headers.GetValues("x-api-key").Single());
        Assert.True(anthropic.Headers.Contains("anthropic-version"));

        var openAi = await AskAsync(AiOptions.OpenAI, "");
        Assert.Equal("https://api.openai.com/v1/models", openAi.RequestUri!.ToString());
        Assert.Equal("Bearer key-1", openAi.Headers.GetValues("Authorization").Single());

        var compatible = await AskAsync(AiOptions.OpenAI, "https://ai.example.test/v1/");
        Assert.Equal("https://ai.example.test/v1/models", compatible.RequestUri!.ToString());

        var azure = await AskAsync(AiOptions.AzureOpenAI, "https://mine.example.test/");
        Assert.StartsWith("https://mine.example.test/openai/deployments?", azure.RequestUri!.ToString());
        Assert.Equal("key-1", azure.Headers.GetValues("api-key").Single());
    }

    [Fact]
    public async Task Only_models_that_can_chat_are_listed()
    {
        var provider = new Provider { Answer = _ => Provider.Json("gpt-5", "gpt-5", "o4-mini", "text-embedding-3-small", "gpt-4o-audio-preview", "whisper-1", "gpt-3.5-turbo-instruct", "gpt-6") };
        Assert.Equal(new[] { "o4-mini", "gpt-6", "gpt-5" }, (await new AiModelCatalog(provider).ListAsync(AiOptions.OpenAI, "", "k", false)).Models);

        // Another service has names of its own
        provider.Answer = _ => Provider.Json("models/gemini-x", "models/gemini-embedding-1", "models/lyria-4", "models/gemini-4-live", "llama-instruct");
        Assert.Equal(new[] { "llama-instruct", "gemini-x" }, (await new AiModelCatalog(provider).ListAsync(AiOptions.OpenAI, "https://ai.example.test", "k", false)).Models);

        // A new kind of name must not empty the list
        provider.Answer = _ => Provider.Json("next-1");
        Assert.Equal(new[] { "next-1" }, (await new AiModelCatalog(provider).ListAsync(AiOptions.OpenAI, "", "k", false)).Models);
    }

    [Fact]
    public async Task A_list_is_kept_for_a_day_for_each_key_and_a_failure_is_not_kept()
    {
        var provider = new Provider();
        var clock = new Clock();
        var catalog = new AiModelCatalog(provider, clock);
        Task<AiModelList> AskAsync(string key = "k", bool refresh = false) => catalog.ListAsync(AiOptions.Anthropic, "", key, refresh);

        await AskAsync();
        await AskAsync();
        Assert.Single(provider.Requests);
        await AskAsync("other");
        Assert.Equal(2, provider.Requests.Count);
        await AskAsync(refresh: true);
        Assert.Equal(3, provider.Requests.Count);
        clock.Now += AiModelCatalog.Lifetime;
        await AskAsync();
        Assert.Equal(4, provider.Requests.Count);

        provider.Answer = _ => Provider.Text(HttpStatusCode.NotFound, "{}");
        Assert.Contains("404", (await AskAsync(refresh: true)).Message);
        provider.Answer = _ => Provider.Json("model-b");
        Assert.Equal(new[] { "model-b" }, (await AskAsync()).Models);
    }

    [Theory]
    [InlineData(401, "{}", "refused the API key", 1)]
    [InlineData(400, "[{\"error\":{\"message\":\"Please pass a valid API key\"}}]", "refused the API key", 1)]
    [InlineData(302, "", "HTTP 302", 1)]
    [InlineData(503, "", "HTTP 503", 2)]
    [InlineData(200, "<html>", "did not send a list", 1)]
    [InlineData(200, "[]", "did not send a list", 1)]
    [InlineData(200, "{\"data\":[]}", "no models", 1)]
    public async Task A_failure_is_explained_and_never_thrown(int status, string body, string expected, int requests)
    {
        var provider = new Provider { Answer = _ => Provider.Text((HttpStatusCode)status, body) };
        var list = await new AiModelCatalog(provider).ListAsync(AiOptions.Anthropic, "", "k", false);

        Assert.Empty(list.Models);
        Assert.Contains(expected, list.Message);
        Assert.Equal(requests, provider.Requests.Count);
    }

    [Theory]
    [InlineData(AiOptions.OpenAI, "", "")]
    [InlineData(AiOptions.AzureOpenAI, "", "k")]
    [InlineData(AiOptions.AzureOpenAI, "http://localhost:1", "k")]
    [InlineData(AiOptions.OpenAI, "http://ai.example.test", "k")]
    [InlineData(AiOptions.OpenAI, "ai.example.test", "k")]
    [InlineData(AiOptions.Anthropic, "", "k\nk")]
    [InlineData("", "", "k")]
    public async Task Nothing_is_sent_when_the_connection_is_not_usable(string name, string endpoint, string key)
    {
        var provider = new Provider();
        var list = await new AiModelCatalog(provider).ListAsync(name, endpoint, key, false);

        Assert.Empty(list.Models);
        Assert.NotEqual("", list.Message);
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_reported()
    {
        var provider = new Provider { Answer = _ => throw new HttpRequestException("no route") };
        Assert.Contains("could not be reached", (await new AiModelCatalog(provider).ListAsync(AiOptions.Anthropic, "", "k", false)).Message);
    }
}
