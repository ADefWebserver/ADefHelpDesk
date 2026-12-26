using Ganss.Xss;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// The one allow-list used everywhere stored or received HTML is shown.
    /// Scripts, event attributes, frames, forms and non-web links are removed.
    /// Formatting, links, lists, tables and images are kept.
    /// </summary>
    public static class HtmlCleaner
    {
        private static readonly HtmlSanitizer _sanitizer = Create();

        private static HtmlSanitizer Create()
        {
            var sanitizer = new HtmlSanitizer();

            foreach (var tag in new[] { "form", "input", "button", "select", "option", "textarea", "iframe", "object", "embed", "style", "link", "meta", "base" })
            {
                sanitizer.AllowedTags.Remove(tag);
            }

            sanitizer.AllowedSchemes.Clear();
            sanitizer.AllowedSchemes.Add("http");
            sanitizer.AllowedSchemes.Add("https");
            sanitizer.AllowedSchemes.Add("mailto");

            // Inline images inside emails
            sanitizer.AllowDataAttributes = false;
            sanitizer.AllowedAttributes.Remove("id");
            sanitizer.AllowedAttributes.Remove("name");

            // Links never get the opener, and are not followed by search engines
            sanitizer.PostProcessNode += (s, e) =>
            {
                if (e.Node is AngleSharp.Dom.IElement element && element.TagName == "A")
                {
                    element.SetAttribute("rel", "noopener noreferrer nofollow");
                    element.SetAttribute("target", "_blank");
                }
            };

            return sanitizer;
        }

        /// <summary>Returns HTML that is safe to show. Null becomes empty.</summary>
        public static string Clean(string html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return "";
            }

            lock (_sanitizer)
            {
                return _sanitizer.Sanitize(html);
            }
        }
    }
}
