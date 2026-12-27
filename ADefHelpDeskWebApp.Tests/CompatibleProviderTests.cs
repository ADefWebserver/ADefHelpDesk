using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using ADefHelpDeskWebApp.NextGen.Ai;
using Microsoft.Extensions.AI;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>
/// Services that speak the OpenAI API but add their own data to a tool call
/// (Google Gemini's thought signature) reject the next request when that data is missing.
/// </summary>
public class CompatibleProviderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));

            // First answer: a tool call that carries extra data. Second answer: the final text.
            string json = Bodies.Count == 1
                ? """
                  {"id":"1","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":null,
                  "tool_calls":[{"id":"call_abc","type":"function","function":{"name":"get_code","arguments":"{}"},"extra_content":{"google":{"thought_signature":"SIG-123"}}}]}}],
                  "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                  """
                : """
                  {"id":"2","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"The code is CODE-9"}}],
                  "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
                  """;

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static IChatClient Client(StubHandler handler, bool withPolicy)
    {
        var options = new OpenAI.OpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            Endpoint = new Uri("https://compatible.example/v1/"),
        };

        if (withPolicy)
        {
            options.AddPolicy(new ToolCallExtrasPolicy(), PipelinePosition.PerCall);
        }

        return new OpenAI.Chat.ChatClient("m", new ApiKeyCredential("test-key"), options).AsIChatClient();
    }

    private static Task<AiLoopResult> AskAsync(IChatClient client) =>
        AiToolLoop.RunAsync(client,
            new List<ChatMessage> { new(ChatRole.User, "Call get_code and repeat it.") },
            new List<AIFunction> { AIFunctionFactory.Create(() => "CODE-9", "get_code", "Returns the code.") },
            maxRounds: 3, maxOutputTokens: 100, onToolCall: null, CancellationToken.None);

    [Fact]
    public async Task Extra_tool_call_data_is_sent_back_with_the_tool_result()
    {
        var handler = new StubHandler();
        var result = await AskAsync(Client(handler, withPolicy: true));

        Assert.Contains("CODE-9", result.Text);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.DoesNotContain("extra_content", handler.Bodies[0]);
        Assert.Contains("\"thought_signature\":\"SIG-123\"", handler.Bodies[1]);
        Assert.Contains("call_abc", handler.Bodies[1]);
    }

    [Fact]
    public async Task Without_the_step_the_extra_data_is_lost()
    {
        // This is why the step exists: the OpenAI library drops fields it does not know
        var handler = new StubHandler();
        await AskAsync(Client(handler, withPolicy: false));

        Assert.DoesNotContain("thought_signature", handler.Bodies[1]);
    }
}
