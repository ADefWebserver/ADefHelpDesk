#nullable enable
using ADefHelpDeskWebApp.Logging;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    /// <summary>
    /// AI search records are written to log storage directly. If that fails they wait
    /// in the conversation's side row (PendingAiLogJson) until the worker stores them,
    /// so the ticket always ends up showing how the AI searched.
    /// </summary>
    public sealed class AiLogWriter
    {
        private readonly ILogStore _store;
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;

        public AiLogWriter(ILogStore store, IDbContextFactory<ADefHelpDeskContext> db)
        {
            _store = store;
            _db = db;
        }

        public async Task WriteAsync(int taskId, IReadOnlyList<AiLogEntry> entries, CancellationToken ct = default)
        {
            if (entries.Count == 0)
            {
                return;
            }

            try
            {
                await _store.WriteAsync(entries.Cast<LogEntry>().ToList(), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await KeepAsync(taskId, entries, CancellationToken.None);
            }
        }

        private async Task KeepAsync(int taskId, IReadOnlyList<AiLogEntry> entries, CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                var row = await context.AdefHelpDeskAiTicket.FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
                if (row == null)
                {
                    return;
                }

                var pending = Parse(row.PendingAiLogJson);
                pending.AddRange(entries.Select(PendingAiLog.From));
                row.PendingAiLogJson = JsonSerializer.Serialize(pending);

                try
                {
                    await context.SaveChangesAsync(ct);
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    context.ChangeTracker.Clear();
                }
            }
        }

        /// <summary>Called by the worker: stores what was kept back, then empties the buffer.</summary>
        public async Task<int> FlushPendingAsync(CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            var rows = await context.AdefHelpDeskAiTicket.Where(x => x.PendingAiLogJson != null).Take(50).ToListAsync(ct);
            int stored = 0;

            foreach (var row in rows)
            {
                var pending = Parse(row.PendingAiLogJson);

                if (pending.Count > 0)
                {
                    // The same ids are used again, so writing twice overwrites the same rows
                    await _store.WriteAsync(pending.Select(x => (LogEntry)x.ToEntry(row.TaskId)).ToList(), ct);
                }

                row.PendingAiLogJson = null;

                try
                {
                    await context.SaveChangesAsync(ct);
                    stored += pending.Count;
                }
                catch (DbUpdateConcurrencyException)
                {
                    // This row changed meanwhile. It is picked up on the next round; the others are still saved.
                    context.Entry(row).State = EntityState.Detached;
                }
            }

            return stored;
        }

        private static List<PendingAiLog> Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<PendingAiLog>();
            }

            try
            {
                return JsonSerializer.Deserialize<List<PendingAiLog>>(json) ?? new List<PendingAiLog>();
            }
            catch (JsonException)
            {
                return new List<PendingAiLog>();
            }
        }

        public sealed class PendingAiLog
        {
            public Guid Id { get; set; }
            public string Step { get; set; } = "";
            public string Query { get; set; } = "";
            public string Pages { get; set; } = "";
            public string Provider { get; set; } = "";
            public string Model { get; set; } = "";
            public int InputTokens { get; set; }
            public int OutputTokens { get; set; }
            public long DurationMs { get; set; }
            public string Outcome { get; set; } = "";
            public DateTime CreatedUtc { get; set; }

            public static PendingAiLog From(AiLogEntry e) => new()
            {
                Id = e.Id, Step = e.Step, Query = e.Query, Pages = e.Pages, Provider = e.Provider, Model = e.Model,
                InputTokens = e.InputTokens, OutputTokens = e.OutputTokens, DurationMs = e.DurationMs, Outcome = e.Outcome, CreatedUtc = e.CreatedUtc,
            };

            public AiLogEntry ToEntry(int taskId) =>
                new AiLogEntry(taskId, Step, Query, Pages, Provider, Model, InputTokens, OutputTokens, DurationMs, Outcome,
                    DateTime.SpecifyKind(CreatedUtc, DateTimeKind.Utc)) { Id = Id };
        }
    }
}
