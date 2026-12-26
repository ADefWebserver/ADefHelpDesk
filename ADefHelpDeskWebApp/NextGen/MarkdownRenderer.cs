#nullable enable
using ADefHelpDeskWebApp.Classes;
using Markdig;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.RegularExpressions;

namespace ADefHelpDeskWebApp.NextGen
{
    /// <summary>
    /// Markdown to safe HTML: raw HTML in the Markdown is not rendered, and the result
    /// is cleaned with the same allow-list as every other HTML the site shows.
    /// </summary>
    public static class MarkdownRenderer
    {
        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .DisableHtml()
            .UsePipeTables()
            .UseAutoLinks()
            .UseEmphasisExtras()
            .Build();

        private static readonly Regex WikiLink = new(@"\[\[([^\[\]\|\r\n]+)(?:\|([^\[\]\r\n]+))?\]\]", RegexOptions.Compiled);

        public static string ToHtml(string? markdown)
        {
            if (string.IsNullOrWhiteSpace(markdown))
            {
                return "";
            }

            return HtmlCleaner.Clean(Markdown.ToHtml(markdown, Pipeline));
        }

        /// <summary>
        /// Knowledgebase pages link to each other with [[Path]] or [[Path|text]].
        /// A missing target is shown as "create this page".
        /// </summary>
        public static string KbToHtml(string? markdown, IReadOnlyCollection<string> existingPaths, string linkPrefix = "knowledgebase?page=")
        {
            if (string.IsNullOrWhiteSpace(markdown))
            {
                return "";
            }

            var known = new HashSet<string>(existingPaths, StringComparer.OrdinalIgnoreCase);

            string withLinks = WikiLink.Replace(markdown, match =>
            {
                string path = Knowledge.KnowledgeStore.NormalizePath(match.Groups[1].Value);
                string text = match.Groups[2].Success ? match.Groups[2].Value.Trim() : path;
                string url = linkPrefix + Uri.EscapeDataString(path);

                // Markdown link syntax; brackets in the text are escaped
                string label = text.Replace("[", "\\[").Replace("]", "\\]");
                return known.Contains(path)
                    ? $"[{label}]({url})"
                    : $"[{label} (create this page)]({url})";
            });

            return ToHtml(withLinks);
        }

        /// <summary>Plain text shown as HTML: encoded, with line breaks kept.</summary>
        public static string TextToHtml(string? text) =>
            string.IsNullOrEmpty(text) ? "" : "<p>" + WebUtility.HtmlEncode(text).ReplaceLineEndings("<br>") + "</p>";
    }
}
