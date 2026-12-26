#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Logging
{
    /// <summary>Reads and writes logs in Azure Table Storage. SQL holds no logs.</summary>
    public interface ILogStore
    {
        /// <summary>Creates the tables; writes, reads and deletes a test row. Throws when storage is not usable.</summary>
        Task ProbeAsync(CancellationToken ct = default);
        Task WriteAsync(IReadOnlyList<LogEntry> entries, CancellationToken ct = default);
        Task<LogPage<TicketLogRow>> ReadTicketAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default);
        Task<LogPage<SystemLogRow>> ReadSystemAsync(SystemLogQuery query, string? continuation, CancellationToken ct = default);
        Task<LogPage<AiLogRow>> ReadAiAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default);
        /// <summary>Written directly, never queued. Throws on failure: no record, no consent.</summary>
        Task WriteConsentAsync(ConsentRecord record, CancellationToken ct = default);
        /// <summary>Deletes a ticket's rows from TicketLog and AiLog.</summary>
        Task DeleteTicketAsync(int taskId, CancellationToken ct = default);
        /// <summary>Counts distinct old SQL log ids that are present. Used to check the upgrade copy.</summary>
        Task<long> CountLegacyAsync(LogTable table, CancellationToken ct = default);
    }

    public enum LogTable { TicketLog, SystemLog, AiLog, ConsentLog }

    public sealed record LogPage<T>(IReadOnlyList<T> Rows, string? Continuation);

    public sealed record SystemLogQuery(DateTime? FromUtc, DateTime? ToUtc, string? LogType, string? Contains, int PageSize = 50);

    /// <summary>One row waiting to be written. CreatedUtc is always UTC.</summary>
    public abstract record LogEntry(DateTime CreatedUtc)
    {
        /// <summary>Part of the row key, so writing the same entry twice overwrites one row.</summary>
        public Guid Id { get; init; } = Guid.NewGuid();
    }

    public sealed record TicketLogEntry(int TaskId, int UserId, string UserName, string Description, DateTime CreatedUtc, int LegacyLogId = 0)
        : LogEntry(CreatedUtc);

    public sealed record SystemLogEntry(string LogType, string UserName, string Message, DateTime CreatedUtc, int LegacyLogId = 0)
        : LogEntry(CreatedUtc);

    public sealed record AiLogEntry(int TaskId, string Step, string Query, string Pages, string Provider, string Model,
        int InputTokens, int OutputTokens, long DurationMs, string Outcome, DateTime CreatedUtc)
        : LogEntry(CreatedUtc);

    public sealed record TicketLogRow(int TaskId, int UserId, string UserName, string Description, DateTime CreatedUtc, int LegacyLogId);

    public sealed record SystemLogRow(string LogType, string UserName, string Message, DateTime CreatedUtc, int LegacyLogId);

    public sealed record AiLogRow(int TaskId, string Step, string Query, string Pages, string Provider, string Model,
        int InputTokens, int OutputTokens, long DurationMs, string Outcome, DateTime CreatedUtc);

    public sealed record ConsentRecord(int UserId, int TaskId, string SiteOrigin, string UserName, string IpAddress,
        string UserAgent, string TextVersion, bool Accepted, DateTime GrantedUtc, DateTime ExpiresUtc);

    /// <summary>Where log storage is, read fresh so that the install wizard can set it while the app runs.</summary>
    public interface ILogStorageSettings
    {
        /// <summary>Null when storage has not been configured yet.</summary>
        string? ConnectionString { get; }
        /// <summary>True when the host configuration supplies the connection (ConnectionStrings:LogTables).</summary>
        bool FromConfiguration { get; }
        string TablePrefix { get; }
        /// <summary>Forget any cached value, after the wizard saved a new connection.</summary>
        void Refresh();
    }
}
