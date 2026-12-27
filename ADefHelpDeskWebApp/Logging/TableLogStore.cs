#nullable enable
using Azure;
using Azure.Data.Tables;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Logging
{
    /// <summary>
    /// Logs in Azure Table Storage (or Azurite). Row keys start with inverted ticks,
    /// so each partition returns its newest rows first without sorting.
    /// </summary>
    public sealed class TableLogStore : ILogStore
    {
        /// <summary>The most rows a text search reads before it returns what it has.</summary>
        public const int MaxScanRows = 5000;
        private const int MaxText = 30000;

        private readonly ILogStorageSettings _settings;
        private readonly ConcurrentDictionary<string, TableServiceClient> _clients = new();
        private readonly ConcurrentDictionary<string, bool> _tablesCreated = new();

        public TableLogStore(ILogStorageSettings settings)
        {
            _settings = settings;
        }

        // ---- Keys -----------------------------------------------------------

        public static string TicketPartition(int taskId) => taskId.ToString("D10", CultureInfo.InvariantCulture);

        public static string UserPartition(int userId) => userId.ToString("D10", CultureInfo.InvariantCulture);

        /// <summary>999912 minus yyyyMM, so the newest month sorts first.</summary>
        public static string SystemPartition(DateTime createdUtc) =>
            (999912 - (createdUtc.Year * 100 + createdUtc.Month)).ToString("D6", CultureInfo.InvariantCulture);

        public static string InvertedTicks(DateTime createdUtc) =>
            (DateTime.MaxValue.Ticks - createdUtc.Ticks).ToString("D19", CultureInfo.InvariantCulture);

        /// <summary>Moved rows use the old id, so copying twice overwrites the same row.</summary>
        public static string RowKey(DateTime createdUtc, int legacyLogId, Guid id = default)
        {
            string unique = legacyLogId > 0
                ? "L" + legacyLogId.ToString("D10", CultureInfo.InvariantCulture)
                : (id == default ? Guid.NewGuid() : id).ToString("N");
            return InvertedTicks(createdUtc) + "-" + unique;
        }

        // ---- Clients --------------------------------------------------------

        private TableClient Table(LogTable table)
        {
            string? connection = _settings.ConnectionString;
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new LogStorageNotConfiguredException();
            }

            var service = _clients.GetOrAdd(connection, c =>
            {
                var options = new TableClientOptions();
                // Fail quickly: the queue does its own, longer, retrying
                options.Retry.MaxRetries = 2;
                options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
                options.Retry.MaxDelay = TimeSpan.FromSeconds(3);
                return new TableServiceClient(c, options);
            });

            return service.GetTableClient(_settings.TablePrefix + table);
        }

        private async Task<TableClient> ReadyTableAsync(LogTable table, CancellationToken ct)
        {
            var client = Table(table);
            string key = client.Uri.AbsoluteUri;

            if (!_tablesCreated.ContainsKey(key))
            {
                await client.CreateIfNotExistsAsync(ct);
                _tablesCreated[key] = true;
            }

            return client;
        }

        // ---- Probe ----------------------------------------------------------

        public async Task ProbeAsync(CancellationToken ct = default)
        {
            foreach (LogTable table in Enum.GetValues<LogTable>())
            {
                // Always ask the service here, in case a table was deleted
                var each = Table(table);
                await each.CreateIfNotExistsAsync(ct);
                _tablesCreated[each.Uri.AbsoluteUri] = true;
            }

            var client = Table(LogTable.SystemLog);
            var probe = new TableEntity("probe", Guid.NewGuid().ToString("N")) { ["Message"] = "probe" };

            await client.UpsertEntityAsync(probe, TableUpdateMode.Replace, ct);
            var read = await client.GetEntityAsync<TableEntity>(probe.PartitionKey, probe.RowKey, cancellationToken: ct);
            if (read.Value.GetString("Message") != "probe")
            {
                throw new InvalidOperationException("The log storage test row could not be read back.");
            }
            await client.DeleteEntityAsync(probe.PartitionKey, probe.RowKey, ETag.All, ct);
        }

        // ---- Write ----------------------------------------------------------

        private static string Cut(string? value) =>
            string.IsNullOrEmpty(value) ? "" : (value.Length <= MaxText ? value : value.Substring(0, MaxText));

        private static DateTime Utc(DateTime value) =>
            value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        private static (LogTable Table, TableEntity Entity) ToEntity(LogEntry entry)
        {
            DateTime created = Utc(entry.CreatedUtc);

            switch (entry)
            {
                case TicketLogEntry t:
                    return (LogTable.TicketLog, new TableEntity(TicketPartition(t.TaskId), RowKey(created, t.LegacyLogId, t.Id))
                    {
                        ["UserId"] = t.UserId,
                        ["UserName"] = Cut(t.UserName),
                        ["Description"] = Cut(t.Description),
                        ["CreatedUtc"] = created,
                        ["LegacyLogId"] = t.LegacyLogId,
                    });

                case SystemLogEntry s:
                    return (LogTable.SystemLog, new TableEntity(SystemPartition(created), RowKey(created, s.LegacyLogId, s.Id))
                    {
                        ["LogType"] = Cut(s.LogType),
                        ["UserName"] = Cut(s.UserName),
                        ["Message"] = Cut(s.Message),
                        ["CreatedUtc"] = created,
                        ["LegacyLogId"] = s.LegacyLogId,
                    });

                case AiLogEntry a:
                    return (LogTable.AiLog, new TableEntity(TicketPartition(a.TaskId), RowKey(created, 0, a.Id))
                    {
                        ["Step"] = Cut(a.Step),
                        ["Query"] = Cut(a.Query),
                        ["Pages"] = Cut(a.Pages),
                        ["Provider"] = Cut(a.Provider),
                        ["Model"] = Cut(a.Model),
                        ["InputTokens"] = a.InputTokens,
                        ["OutputTokens"] = a.OutputTokens,
                        ["DurationMs"] = a.DurationMs,
                        ["Outcome"] = Cut(a.Outcome),
                        ["CreatedUtc"] = created,
                    });

                default:
                    throw new NotSupportedException(entry.GetType().Name);
            }
        }

        public async Task WriteAsync(IReadOnlyList<LogEntry> entries, CancellationToken ct = default)
        {
            if (entries.Count == 0)
            {
                return;
            }

            // Announced before the deleted tickets are looked up: a delete either sees this write
            // and waits for it, or this write sees the delete
            var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _writing.TryAdd(writing, true);

            try
            {
                await WriteRowsAsync(entries.Where(x => !IsDeleted(x)).ToList(), ct);
            }
            finally
            {
                _writing.TryRemove(writing, out _);
                writing.SetResult();
            }
        }

        // Tickets deleted by this server. Their rows may still wait in the log queue, or in a
        // running AI answer, and must not come back. Ticket ids are never used again.
        private readonly ConcurrentDictionary<int, bool> _deletedTickets = new();
        private readonly ConcurrentDictionary<TaskCompletionSource, bool> _writing = new();

        private bool IsDeleted(LogEntry entry) => entry switch
        {
            TicketLogEntry ticket => _deletedTickets.ContainsKey(ticket.TaskId),
            AiLogEntry ai => _deletedTickets.ContainsKey(ai.TaskId),
            _ => false,
        };

        private async Task WriteRowsAsync(IReadOnlyList<LogEntry> entries, CancellationToken ct)
        {
            // A batch must stay inside one table and one partition, 100 rows at most.
            // Two rows with the same key in one batch are not allowed, so the last wins.
            var groups = entries.Select(ToEntity)
                .GroupBy(x => (x.Table, x.Entity.PartitionKey));

            foreach (var group in groups)
            {
                var client = await ReadyTableAsync(group.Key.Table, ct);
                var rows = group.Select(x => x.Entity)
                    .GroupBy(x => x.RowKey).Select(x => x.Last()).ToList();

                foreach (var chunk in rows.Chunk(100))
                {
                    var actions = chunk.Select(x => new TableTransactionAction(TableTransactionActionType.UpsertReplace, x));
                    await client.SubmitTransactionAsync(actions, ct);
                }
            }
        }

        public async Task WriteConsentAsync(ConsentRecord record, CancellationToken ct = default)
        {
            var client = await ReadyTableAsync(LogTable.ConsentLog, ct);
            DateTime granted = Utc(record.GrantedUtc);

            var entity = new TableEntity(UserPartition(record.UserId), RowKey(granted, 0))
            {
                ["TaskId"] = record.TaskId,
                ["SiteOrigin"] = Cut(record.SiteOrigin),
                ["UserName"] = Cut(record.UserName),
                ["IpAddress"] = Cut(record.IpAddress),
                ["UserAgent"] = Cut(record.UserAgent),
                ["TextVersion"] = Cut(record.TextVersion),
                ["Accepted"] = record.Accepted,
                ["GrantedUtc"] = granted,
                ["ExpiresUtc"] = Utc(record.ExpiresUtc),
            };

            await client.AddEntityAsync(entity, ct);
        }

        // ---- Read -----------------------------------------------------------

        // Our own continuation: the last key returned. It is plain text, so it
        // also works across servers and after a restart.
        private static string MakeContinuation(TableEntity last) => last.PartitionKey + "|" + last.RowKey;

        private static string? AfterFilter(string? continuation)
        {
            if (string.IsNullOrWhiteSpace(continuation))
            {
                return null;
            }

            int bar = continuation.IndexOf('|');
            if (bar < 1 || bar == continuation.Length - 1)
            {
                return null;
            }

            string pk = continuation.Substring(0, bar);
            string rk = continuation.Substring(bar + 1);

            // Keys are digits, letters and dashes only. Anything else is ignored.
            if (!pk.All(c => char.IsLetterOrDigit(c)) || !rk.All(c => char.IsLetterOrDigit(c) || c == '-'))
            {
                return null;
            }

            return $"(PartitionKey gt '{pk}' or (PartitionKey eq '{pk}' and RowKey gt '{rk}'))";
        }

        private static string And(params string?[] parts) =>
            string.Join(" and ", parts.Where(x => !string.IsNullOrEmpty(x)));

        private static DateTime Created(TableEntity e) =>
            e.GetDateTimeOffset("CreatedUtc")?.UtcDateTime ?? DateTime.MinValue;

        private async Task<LogPage<T>> ReadPartitionAsync<T>(LogTable table, string partition, int pageSize, string? continuation,
            Func<TableEntity, T> map, CancellationToken ct)
        {
            pageSize = Math.Clamp(pageSize, 1, 1000);
            var client = await ReadyTableAsync(table, ct);
            string filter = And($"PartitionKey eq '{partition}'", AfterFilter(continuation));

            var rows = new List<T>();
            TableEntity? last = null;
            bool more = false;

            await foreach (var entity in client.QueryAsync<TableEntity>(filter, pageSize + 1, cancellationToken: ct))
            {
                if (rows.Count == pageSize)
                {
                    more = true;
                    break;
                }

                rows.Add(map(entity));
                last = entity;
            }

            return new LogPage<T>(rows, more && last != null ? MakeContinuation(last) : null);
        }

        public Task<LogPage<TicketLogRow>> ReadTicketAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) =>
            ReadPartitionAsync(LogTable.TicketLog, TicketPartition(taskId), pageSize, continuation, e => new TicketLogRow(
                taskId,
                e.GetInt32("UserId") ?? -1,
                e.GetString("UserName") ?? "",
                e.GetString("Description") ?? "",
                Created(e),
                e.GetInt32("LegacyLogId") ?? 0), ct);

        public Task<LogPage<AiLogRow>> ReadAiAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) =>
            ReadPartitionAsync(LogTable.AiLog, TicketPartition(taskId), pageSize, continuation, e => new AiLogRow(
                taskId,
                e.GetString("Step") ?? "",
                e.GetString("Query") ?? "",
                e.GetString("Pages") ?? "",
                e.GetString("Provider") ?? "",
                e.GetString("Model") ?? "",
                e.GetInt32("InputTokens") ?? 0,
                e.GetInt32("OutputTokens") ?? 0,
                e.GetInt64("DurationMs") ?? 0,
                e.GetString("Outcome") ?? "",
                Created(e)), ct);

        public async Task<LogPage<SystemLogRow>> ReadSystemAsync(SystemLogQuery query, string? continuation, CancellationToken ct = default)
        {
            int pageSize = Math.Clamp(query.PageSize, 1, 1000);
            var client = await ReadyTableAsync(LogTable.SystemLog, ct);

            // Partitions are six digits; "probe" rows are never returned.
            var parts = new List<string?> { "PartitionKey lt 'a'" };

            if (query.ToUtc.HasValue)
            {
                // Newest allowed row: partitions at or after its month, by inverted order
                parts.Add($"PartitionKey ge '{SystemPartition(Utc(query.ToUtc.Value))}'");
            }

            if (query.FromUtc.HasValue)
            {
                parts.Add($"PartitionKey le '{SystemPartition(Utc(query.FromUtc.Value))}'");
            }

            if (!string.IsNullOrWhiteSpace(query.LogType))
            {
                parts.Add($"LogType eq '{query.LogType.Replace("'", "''")}'");
            }

            parts.Add(AfterFilter(continuation));

            string? contains = string.IsNullOrWhiteSpace(query.Contains) ? null : query.Contains.Trim();
            var rows = new List<SystemLogRow>();
            TableEntity? last = null;
            bool more = false;
            int scanned = 0;

            await foreach (var entity in client.QueryAsync<TableEntity>(And(parts.ToArray()), 1000, cancellationToken: ct))
            {
                if (rows.Count == pageSize || scanned == MaxScanRows)
                {
                    more = true;
                    break;
                }

                scanned++;
                last = entity;

                DateTime created = Created(entity);

                // The month range above is coarse; the exact times are checked here
                if (query.FromUtc.HasValue && created < Utc(query.FromUtc.Value))
                {
                    continue;
                }

                if (query.ToUtc.HasValue && created > Utc(query.ToUtc.Value))
                {
                    continue;
                }

                string message = entity.GetString("Message") ?? "";

                // Table Storage cannot search text, so that is done here
                if (contains != null && message.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                rows.Add(new SystemLogRow(
                    entity.GetString("LogType") ?? "",
                    entity.GetString("UserName") ?? "",
                    message,
                    created,
                    entity.GetInt32("LegacyLogId") ?? 0));
            }

            return new LogPage<SystemLogRow>(rows, more && last != null ? MakeContinuation(last) : null);
        }

        // ---- Delete and count ----------------------------------------------

        /// <summary>
        /// Deletes a ticket's rows for good: rows of the ticket that are still queued are dropped when
        /// they are written, and writes that are under way are finished before the rows are deleted.
        /// </summary>
        public async Task DeleteTicketAsync(int taskId, CancellationToken ct = default)
        {
            _deletedTickets[taskId] = true;
            await Task.WhenAll(_writing.Keys.Select(x => x.Task)).WaitAsync(TimeSpan.FromSeconds(30), ct);

            foreach (var table in new[] { LogTable.TicketLog, LogTable.AiLog })
            {
                var client = await ReadyTableAsync(table, ct);
                string partition = TicketPartition(taskId);
                var keys = new List<string>();

                await foreach (var entity in client.QueryAsync<TableEntity>($"PartitionKey eq '{partition}'", 1000, new[] { "RowKey" }, ct))
                {
                    keys.Add(entity.RowKey);
                }

                foreach (var chunk in keys.Chunk(100))
                {
                    var actions = chunk.Select(x => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(partition, x) { ETag = ETag.All }));
                    await client.SubmitTransactionAsync(actions, ct);
                }
            }
        }

        public async Task<long> CountLegacyAsync(LogTable table, CancellationToken ct = default)
        {
            var client = await ReadyTableAsync(table, ct);
            var ids = new HashSet<int>();

            await foreach (var entity in client.QueryAsync<TableEntity>("LegacyLogId gt 0", 1000, new[] { "LegacyLogId" }, ct))
            {
                int? id = entity.GetInt32("LegacyLogId");
                if (id.HasValue)
                {
                    ids.Add(id.Value);
                }
            }

            return ids.Count;
        }
    }

    public sealed class LogStorageNotConfiguredException : InvalidOperationException
    {
        public LogStorageNotConfiguredException() : base("Log storage has not been set up yet.") { }
    }
}
