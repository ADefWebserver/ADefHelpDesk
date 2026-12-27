#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public static class OutboxState
    {
        public const string Pending = "Pending";
        public const string Sent = "Sent";
        public const string Failed = "Failed";
    }

    /// <summary>
    /// Email is not sent during the click. A row is saved here, in the same transaction
    /// as the work that caused it, and the background worker sends it with retries.
    /// </summary>
    public static class Outbox
    {
        /// <summary>Retry waits in minutes after the first, second, third and fourth failure. The fifth failure is final.</summary>
        public static readonly int[] RetryMinutes = { 1, 5, 30, 120 };
        public const int MaxAttempts = 5;
        /// <summary>How long one server holds the email it is sending. Longer than Email.SendTimeout.</summary>
        public const int LeaseMinutes = 5;
        /// <summary>How many emails one round of the worker sends at most.</summary>
        public const int MaxPerRound = 20;

        /// <summary>
        /// Adds an email to the context (the caller saves). The dedupe key is unique:
        /// adding the same key twice is ignored, so nothing is emailed twice.
        /// </summary>
        public static async Task<bool> AddAsync(ADefHelpDeskContext context, int? taskId, string dedupeKey, string toEmail, string toName,
            string fromName, string subject, string bodyHtml, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(toEmail))
            {
                return false;
            }

            if (await context.AdefHelpDeskOutbox.AnyAsync(x => x.DedupeKey == dedupeKey, ct))
            {
                return false;
            }

            context.AdefHelpDeskOutbox.Add(new AdefHelpDeskOutbox
            {
                TaskId = taskId,
                DedupeKey = Cut(dedupeKey, 100),
                ToEmail = Cut(toEmail.Trim(), 350),
                ToName = Cut(toName ?? "", 350),
                FromName = Cut(fromName ?? "", 100),
                Subject = Cut(subject ?? "", 200),
                BodyHtml = bodyHtml ?? "",
                State = OutboxState.Pending,
                Attempts = 0,
                NextAttemptUtc = DateTime.UtcNow,
            });

            return true;
        }

        private static string Cut(string value, int max) => value.Length <= max ? value : value.Substring(0, max);
    }
}
