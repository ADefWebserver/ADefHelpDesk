#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Upgrade
{
    public sealed record UpgradeProgress(string Step, long Done, long Total);
    public sealed record UpgradeResult(bool Ok, string? FailedStep, string? Message);
    public sealed record LogMigrationResult(long TicketSource, long TicketCopied, long SystemSource, long SystemCopied)
    {
        /// <summary>Every source row is present in storage.</summary>
        public bool Complete => TicketSource == TicketCopied && SystemSource == SystemCopied;
    }

    /// <summary>
    /// Copies the two SQL log tables to Table Storage. It reads the old tables with
    /// plain SQL (their entities are gone), in blocks of 1,000 by LogID, and saves the
    /// last id copied, so it can be stopped and resumed. Copying a row twice overwrites
    /// the same row, because the key contains the old id.
    /// </summary>
    public sealed class LogMigrator
    {
        public const string ZoneSetting = "Upgrade:LogTimeZone";
        public const string CheckpointSetting = "Upgrade:LogCheckpoint";
        private const int BlockSize = 1000;

        private readonly IConfiguration _config;
        private readonly ILogStore _store;

        public LogMigrator(IConfiguration config, ILogStore store)
        {
            _config = config;
            _store = store;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        /// <summary>The zone saved by an earlier, unfinished copy; null when none was started.</summary>
        public async Task<TimeZoneInfo?> SavedZoneAsync(CancellationToken ct = default)
        {
            try
            {
                string? id = await SettingsTable.GetAsync(Connection, ZoneSetting, ct);
                return string.IsNullOrWhiteSpace(id) ? null : TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Old log times are local with no zone recorded. A time the clock skipped moves
        /// forward by the size of the gap; a time that happened twice is read as standard time.
        /// </summary>
        public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);

            if (zone.IsInvalidTime(local))
            {
                TimeSpan gap = zone.GetUtcOffset(local.AddHours(3)) - zone.GetUtcOffset(local.AddHours(-3));
                local = local.Add(gap.Duration());
            }

            if (zone.IsAmbiguousTime(local))
            {
                return DateTime.SpecifyKind(local - zone.BaseUtcOffset, DateTimeKind.Utc);
            }

            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }

        public async Task<LogMigrationResult> CopyAsync(TimeZoneInfo sourceZone, IProgress<UpgradeProgress>? progress, CancellationToken ct)
        {
            // The zone is saved before the first row and never changed afterwards,
            // because the row key contains the time.
            TimeZoneInfo zone = await SavedZoneAsync(ct) ?? sourceZone;
            await SettingsTable.SetAsync(Connection, ZoneSetting, zone.Id, ct);

            var (ticketLast, systemLast) = await ReadCheckpointAsync(ct);

            long ticketTotal = await CountAsync("ADefHelpDesk_Log", ct);
            long systemTotal = await CountAsync("ADefHelpDesk_SystemLog", ct);

            // ---- Ticket log
            long done = await CountAsync("ADefHelpDesk_Log", ct, ticketLast);
            done = ticketTotal - done;
            progress?.Report(new UpgradeProgress("Copying ticket log", done, ticketTotal));

            while (ticketTotal > 0)
            {
                ct.ThrowIfCancellationRequested();
                var block = new List<LogEntry>(BlockSize);
                int last = ticketLast;

                await using (var conn = new SqlConnection(Connection))
                {
                    await conn.OpenAsync(ct);
                    await using var cmd = new SqlCommand(
                        $"SELECT TOP {BlockSize} LogID, TaskID, LogDescription, DateCreated, UserID FROM ADefHelpDesk_Log WHERE LogID > @last ORDER BY LogID", conn);
                    cmd.Parameters.AddWithValue("@last", ticketLast);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        last = reader.GetInt32(0);
                        block.Add(new TicketLogEntry(
                            reader.GetInt32(1),
                            reader.GetInt32(4),
                            "",
                            reader.IsDBNull(2) ? "" : reader.GetString(2),
                            ToUtc(reader.GetDateTime(3), zone),
                            last));
                    }
                }

                if (block.Count == 0)
                {
                    break;
                }

                await _store.WriteAsync(block, ct);
                ticketLast = last;
                await SaveCheckpointAsync(ticketLast, systemLast, ct);

                done += block.Count;
                progress?.Report(new UpgradeProgress("Copying ticket log", done, ticketTotal));
            }

            // ---- System log
            done = systemTotal - await CountAsync("ADefHelpDesk_SystemLog", ct, systemLast);
            progress?.Report(new UpgradeProgress("Copying system log", done, systemTotal));

            while (systemTotal > 0)
            {
                ct.ThrowIfCancellationRequested();
                var block = new List<LogEntry>(BlockSize);
                int last = systemLast;

                await using (var conn = new SqlConnection(Connection))
                {
                    await conn.OpenAsync(ct);
                    await using var cmd = new SqlCommand(
                        $"SELECT TOP {BlockSize} LogID, LogType, LogMessage, UserName, CreatedDate FROM ADefHelpDesk_SystemLog WHERE LogID > @last ORDER BY LogID", conn);
                    cmd.Parameters.AddWithValue("@last", systemLast);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        last = reader.GetInt32(0);
                        block.Add(new SystemLogEntry(
                            reader.IsDBNull(1) ? "" : reader.GetString(1),
                            reader.IsDBNull(3) ? "" : reader.GetString(3),
                            reader.IsDBNull(2) ? "" : reader.GetString(2),
                            ToUtc(reader.GetDateTime(4), zone),
                            last));
                    }
                }

                if (block.Count == 0)
                {
                    break;
                }

                await _store.WriteAsync(block, ct);
                systemLast = last;
                await SaveCheckpointAsync(ticketLast, systemLast, ct);

                done += block.Count;
                progress?.Report(new UpgradeProgress("Copying system log", done, systemTotal));
            }

            return await CheckAsync(progress, ct);
        }

        /// <summary>Counts the source rows and the distinct old ids now in storage.</summary>
        public async Task<LogMigrationResult> CheckAsync(IProgress<UpgradeProgress>? progress, CancellationToken ct)
        {
            long ticketTotal = await CountAsync("ADefHelpDesk_Log", ct);
            long systemTotal = await CountAsync("ADefHelpDesk_SystemLog", ct);

            progress?.Report(new UpgradeProgress("Checking the copy", 0, 2));
            long ticketCopied = ticketTotal == 0 ? 0 : await _store.CountLegacyAsync(LogTable.TicketLog, ct);
            progress?.Report(new UpgradeProgress("Checking the copy", 1, 2));
            long systemCopied = systemTotal == 0 ? 0 : await _store.CountLegacyAsync(LogTable.SystemLog, ct);
            progress?.Report(new UpgradeProgress("Checking the copy", 2, 2));

            return new LogMigrationResult(ticketTotal, ticketCopied, systemTotal, systemCopied);
        }

        /// <summary>Rows in an old log table (0 when the table is gone), optionally only those after an id.</summary>
        private async Task<long> CountAsync(string table, CancellationToken ct, int afterId = 0)
        {
            await using var conn = new SqlConnection(Connection);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                $"IF OBJECT_ID('{table}') IS NULL SELECT CAST(0 AS bigint) ELSE EXEC('SELECT COUNT_BIG(*) FROM {table} WHERE LogID > ' + @after)", conn);
            cmd.Parameters.AddWithValue("@after", afterId.ToString(CultureInfo.InvariantCulture));
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        private async Task<(int Ticket, int System)> ReadCheckpointAsync(CancellationToken ct)
        {
            string? value = await SettingsTable.GetAsync(Connection, CheckpointSetting, ct);
            string[] parts = (value ?? "").Split(',');

            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ticket)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int system))
            {
                return (ticket, system);
            }

            return (0, 0);
        }

        private Task SaveCheckpointAsync(int ticket, int system, CancellationToken ct) =>
            SettingsTable.SetAsync(Connection, CheckpointSetting,
                ticket.ToString(CultureInfo.InvariantCulture) + "," + system.ToString(CultureInfo.InvariantCulture), ct);
    }
}
