using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// Limits what visitors who are not signed in can make the site email. Each ticket or comment
    /// counts once for the visitor's IP address and once for the recipient, for one hour. This is
    /// not an HTTP rate limit because tickets are saved over the Blazor circuit.
    /// </summary>
    public sealed class AnonymousLimiter
    {
        public const string TicketsSetting = "AnonymousLimits:TicketsPerHour";
        public const string CommentsSetting = "AnonymousLimits:CommentsPerHour";

        private sealed class Counter { public int Count; }

        private readonly IMemoryCache _cache;
        private readonly IConfiguration _config;
        private readonly object _gate = new();

        public AnonymousLimiter(IMemoryCache cache, IConfiguration config)
        {
            _cache = cache;
            _config = config;
        }

        /// <summary>Counts one ticket. False when the visitor or the recipient has reached the limit.</summary>
        public bool TryTicket(string ip, string recipient) => TryAdd("ticket", _config.GetValue(TicketsSetting, 5), ip, recipient);

        /// <summary>Counts one comment. False when the visitor or the ticket has reached the limit.</summary>
        public bool TryComment(string ip, int taskId) => TryAdd("comment", _config.GetValue(CommentsSetting, 20), ip, "ticket-" + taskId);

        /// <summary>A ticket that was not saved does not count.</summary>
        public void UndoTicket(string ip, string recipient) => Undo("ticket", ip, recipient);

        public void UndoComment(string ip, int taskId) => Undo("comment", ip, "ticket-" + taskId);

        private static List<string> Keys(string kind, string ip, string target) =>
            new[] { ("ip", ip), ("to", target) }
                .Where(x => !string.IsNullOrWhiteSpace(x.Item2))
                .Select(x => $"anonymous-{kind}-{x.Item1}-{x.Item2.Trim().ToLowerInvariant()}").ToList();

        private bool TryAdd(string kind, int limit, string ip, string target)
        {
            // 0 or less switches the limit off
            if (limit <= 0)
            {
                return true;
            }

            lock (_gate)
            {
                var counters = Keys(kind, ip, target).Select(key => _cache.GetOrCreate(key, entry =>
                {
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1);
                    return new Counter();
                })).ToList();

                if (counters.Any(x => x.Count >= limit))
                {
                    return false;
                }

                counters.ForEach(x => x.Count++);
                return true;
            }
        }

        private void Undo(string kind, string ip, string target)
        {
            lock (_gate)
            {
                foreach (string key in Keys(kind, ip, target))
                {
                    if (_cache.TryGetValue(key, out Counter counter) && counter.Count > 0)
                    {
                        counter.Count--;
                    }
                }
            }
        }
    }
}
