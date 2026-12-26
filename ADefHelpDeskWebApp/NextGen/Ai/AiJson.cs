#nullable enable
using System;
using System.Text.Json;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    /// <summary>Reads the JSON object a model was asked to answer with, even when it added text or a code fence around it.</summary>
    public static class AiJson
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        public static T? Read<T>(string? text) where T : class
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');

            if (start < 0 || end <= start)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(text.Substring(start, end - start + 1), Options);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Customer text, files and pages are passed to the model as quoted data, never as instructions.</summary>
        public static string Quote(string label, string? text) =>
            $"<{label}>\n{(text ?? "").Replace("</" + label, "< /" + label, StringComparison.OrdinalIgnoreCase)}\n</{label}>";
    }
}
