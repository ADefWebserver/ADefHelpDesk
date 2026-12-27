#nullable enable
using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Microsoft.Extensions.FileProviders;
using System;
using System.Collections.Generic;
using System.IO;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// The customer and administrator guides. They are Markdown files that ship with the app
    /// (wwwroot/help), written with links that work on GitHub. Here those links are changed to
    /// the site's own addresses. Only these files are read, never text that someone entered.
    /// </summary>
    public static class HelpGuides
    {
        public const string Customers = "customers";
        public const string Administrators = "administrators";

        private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
        {
            [Customers] = "customer-guide.md",
            [Administrators] = "administrator-guide.md",
        };

        private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
            .DisableHtml()
            .UsePipeTables()
            .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
            .Build();

        /// <summary>The guide as HTML, or null when there is no such guide.</summary>
        public static string? Read(IFileProvider webRoot, string guide)
        {
            if (!Files.TryGetValue(guide, out string? name))
            {
                return null;
            }

            var file = webRoot.GetFileInfo("help/" + name);

            if (!file.Exists)
            {
                return null;
            }

            using var reader = new StreamReader(file.CreateReadStream());
            string markdown = reader.ReadToEnd()
                .Replace("](images/", "](help/images/")
                .Replace("](#", $"](help/{guide.ToLowerInvariant()}#");

            foreach (var other in Files)
            {
                markdown = markdown.Replace($"]({other.Value})", $"](help/{other.Key})");
            }

            return Markdown.ToHtml(markdown, Pipeline);
        }
    }
}
