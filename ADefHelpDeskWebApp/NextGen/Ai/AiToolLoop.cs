#nullable enable
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    /// <summary>One tool call made by the model, reported to the caller for the AI log.</summary>
    public sealed record AiToolCall(string Name, IDictionary<string, object?> Arguments, string Result,
        long DurationMs, long InputTokens, long OutputTokens, bool Failed);

    public sealed record AiLoopResult(string Text, int Rounds, long InputTokens, long OutputTokens, bool HitRoundLimit);

    /// <summary>
    /// The request, run tools, repeat loop, written by hand so that every tool call can
    /// be logged and the number of rounds is limited. It works with any IChatClient.
    /// </summary>
    public static class AiToolLoop
    {
        public static async Task<AiLoopResult> RunAsync(IChatClient client, List<ChatMessage> messages,
            IReadOnlyList<AIFunction> tools, int maxRounds, int maxOutputTokens,
            Func<AiToolCall, Task>? onToolCall, CancellationToken ct, ChatResponseFormat? responseFormat = null)
        {
            var options = new ChatOptions { MaxOutputTokens = maxOutputTokens };

            if (tools.Count > 0)
            {
                options.Tools = tools.Cast<AITool>().ToList();
            }

            if (responseFormat != null)
            {
                options.ResponseFormat = responseFormat;
            }

            long inputTokens = 0;
            long outputTokens = 0;

            for (int round = 1; ; round++)
            {
                // After the last allowed round the model must answer with what it has
                if (round > maxRounds)
                {
                    options = new ChatOptions { MaxOutputTokens = maxOutputTokens, ResponseFormat = responseFormat };
                    messages.Add(new ChatMessage(ChatRole.User, "You cannot use more tools. Answer now with what you have."));
                }

                var watch = Stopwatch.StartNew();
                ChatResponse response = await CallWithOneRetryAsync(client, messages, options, ct);
                watch.Stop();

                long callInput = response.Usage?.InputTokenCount ?? 0;
                long callOutput = response.Usage?.OutputTokenCount ?? 0;
                inputTokens += callInput;
                outputTokens += callOutput;

                messages.AddRange(response.Messages);

                var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();

                if (calls.Count == 0 || round > maxRounds)
                {
                    return new AiLoopResult(response.Text ?? "", Math.Min(round, maxRounds), inputTokens, outputTokens, round > maxRounds);
                }

                // Every call gets a result, all in one message
                var results = new List<AIContent>();
                bool first = true;

                foreach (var call in calls)
                {
                    var tool = tools.FirstOrDefault(x => x.Name == call.Name);
                    var arguments = call.Arguments ?? new Dictionary<string, object?>();
                    var toolWatch = Stopwatch.StartNew();
                    string result;
                    bool failed = false;

                    if (tool == null)
                    {
                        result = "Error: there is no tool named " + call.Name;
                        failed = true;
                    }
                    else
                    {
                        try
                        {
                            object? value = await tool.InvokeAsync(new AIFunctionArguments(arguments), ct);
                            result = value switch
                            {
                                null => "",
                                string text => text,
                                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? "",
                                _ => JsonSerializer.Serialize(value),
                            };
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            result = "Error: " + ex.GetBaseException().Message;
                            failed = true;
                        }
                    }

                    toolWatch.Stop();
                    results.Add(new FunctionResultContent(call.CallId, result));

                    if (onToolCall != null)
                    {
                        // The tokens of the model call that asked for the tools are reported once
                        await onToolCall(new AiToolCall(call.Name, arguments, result,
                            toolWatch.ElapsedMilliseconds + (first ? watch.ElapsedMilliseconds : 0),
                            first ? callInput : 0, first ? callOutput : 0, failed));
                    }

                    first = false;
                }

                messages.Add(new ChatMessage(ChatRole.Tool, results));
            }
        }

        /// <summary>One retry for 408, 429 and 5xx (and network errors). None for 401 and 403.</summary>
        private static async Task<ChatResponse> CallWithOneRetryAsync(IChatClient client, List<ChatMessage> messages, ChatOptions options, CancellationToken ct)
        {
            try
            {
                return await client.GetResponseAsync(messages, options, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsTransient(ex))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                return await client.GetResponseAsync(messages, options, ct);
            }
        }

        internal static bool IsTransient(Exception ex)
        {
            int? status = StatusOf(ex);

            if (status.HasValue)
            {
                return status == 408 || status == 429 || status >= 500;
            }

            return ex is System.Net.Http.HttpRequestException || ex is System.IO.IOException || ex is TransientAiException;
        }

        private static int? StatusOf(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case System.ClientModel.ClientResultException client:
                        return client.Status;
                    case System.Net.Http.HttpRequestException { StatusCode: not null } http:
                        return (int)http.StatusCode.Value;
                }

                // The Anthropic SDK's exceptions carry a StatusCode property
                var property = e.GetType().GetProperty("StatusCode");
                if (property != null)
                {
                    object? value = property.GetValue(e);
                    if (value is System.Net.HttpStatusCode code)
                    {
                        return (int)code;
                    }

                    if (value is int number)
                    {
                        return number;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>Thrown by test clients to stand for a 5xx answer.</summary>
    public sealed class TransientAiException : Exception
    {
        public TransientAiException(string message) : base(message) { }
    }
}
