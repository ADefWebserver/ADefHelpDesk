#nullable enable
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    /// <summary>
    /// For services that speak the OpenAI API but add their own data to a tool call
    /// (Google Gemini adds "extra_content" with a thought signature and rejects the next
    /// request when it is missing). The OpenAI library drops fields it does not know, so
    /// this step remembers the extra data of each tool call in a response and puts it
    /// back when the same tool call is sent in a later request.
    /// Only used when a custom endpoint is set.
    /// </summary>
    public sealed class ToolCallExtrasPolicy : PipelinePolicy
    {
        private const string ExtraName = "extra_content";
        private const int MaxRemembered = 5000;

        // Tool call id -> the extra data, as JSON. Kept in memory: a tool call is only
        // sent back within the same answer, seconds later.
        private readonly ConcurrentDictionary<string, string> _extras = new();

        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            PutBack(message);
            ProcessNext(message, pipeline, currentIndex);
            Remember(message);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            PutBack(message);
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
            Remember(message);
        }

        private void PutBack(PipelineMessage message)
        {
            if (_extras.IsEmpty || message.Request.Content == null)
            {
                return;
            }

            try
            {
                using var buffer = new MemoryStream();
                message.Request.Content.WriteTo(buffer, message.CancellationToken);

                if (JsonNode.Parse(buffer.ToArray()) is not JsonObject body || body["messages"] is not JsonArray messages)
                {
                    return;
                }

                bool changed = false;

                foreach (var item in messages)
                {
                    if (item is not JsonObject chat || chat["tool_calls"] is not JsonArray calls)
                    {
                        continue;
                    }

                    foreach (var call in calls)
                    {
                        if (call is JsonObject toolCall && toolCall[ExtraName] == null
                            && toolCall["id"] is JsonValue id && id.TryGetValue(out string? key) && key != null
                            && _extras.TryGetValue(key, out string? extra))
                        {
                            toolCall[ExtraName] = JsonNode.Parse(extra);
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    message.Request.Content = BinaryContent.Create(BinaryData.FromString(body.ToJsonString()));
                }
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                // Not a chat request this step understands: send it unchanged
            }
        }

        private void Remember(PipelineMessage message)
        {
            var response = message.Response;

            if (response == null || response.IsError || !message.BufferResponse)
            {
                return;
            }

            try
            {
                using var document = JsonDocument.Parse(response.Content.ToMemory());

                if (!document.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
                {
                    return;
                }

                foreach (var choice in choices.EnumerateArray())
                {
                    if (!choice.TryGetProperty("message", out var chat) || !chat.TryGetProperty("tool_calls", out var calls)
                        || calls.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                            && call.TryGetProperty(ExtraName, out var extra))
                        {
                            if (_extras.Count >= MaxRemembered)
                            {
                                _extras.Clear();
                            }

                            _extras[id.GetString()!] = extra.GetRawText();
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Not JSON, or not read yet: nothing to remember
            }
        }
    }
}
