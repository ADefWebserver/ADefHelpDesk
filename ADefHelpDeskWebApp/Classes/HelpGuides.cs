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

        /// <summary>
        /// Where the guides load their images from on GitHub, whose own image server often refuses them.
        /// The site shows its own copies, in wwwroot/help/images. Keep the two the same.
        /// </summary>
        public const string PublicImages = "https://adefhelpdesk.com/uploads/help6/";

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
                .Replace($"]({PublicImages}", "](help/images/")
                .Replace("](#", $"](help/{guide.ToLowerInvariant()}#");

            foreach (var other in Files)
            {
                markdown = markdown.Replace($"]({other.Value})", $"](help/{other.Key})");
            }

            return Markdown.ToHtml(markdown, Pipeline);
        }
    }
}
