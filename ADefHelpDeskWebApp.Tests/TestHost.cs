using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.Upgrade;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>The few host objects the services need, without starting a web server.</summary>
public static class TestHost
{
    public static IConfiguration Config(string db, string? storage = null)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = db };
        if (storage != null)
        {
            values["ConnectionStrings:LogTables"] = storage;
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>Each test gets its own tables, so tests never see each other's log rows.</summary>
    public static FixedLogStorageSettings Storage(string? connection) =>
        new(connection, "T" + Guid.NewGuid().ToString("N").Substring(0, 12));

    public static UpgradeRunner Runner(string db, ILogStorageSettings storage, ILogStore? store = null)
    {
        var config = Config(db);
        store ??= new TableLogStore(storage);
        return new UpgradeRunner(config, new FakeEnvironment(), store, storage, new LogMigrator(config, store), new UpgradeGate(config));
    }

    /// <summary>A storage address where nothing listens.</summary>
    public const string DeadStorage =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;TableEndpoint=http://127.0.0.1:9/devstoreaccount1;";
}

public sealed class FakeEnvironment : IWebHostEnvironment
{
    public string WebRootPath { get; set; } = TestPaths.ContentRoot;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string ApplicationName { get; set; } = "ADefHelpDeskWebApp";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = TestPaths.ContentRoot;
    public string EnvironmentName { get; set; } = "Development";
}

/// <summary>Wraps a log store so that a test can make writes fail or wait.</summary>
public sealed class FaultyLogStore(ILogStore inner) : ILogStore
{
    /// <summary>Writes that succeed before every later write throws. Negative: never fail.</summary>
    public int FailAfterWrites { get; set; } = -1;
    /// <summary>When set, the first write waits for it.</summary>
    public TaskCompletionSource? Hold { get; set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _writes;

    public async Task WriteAsync(IReadOnlyList<LogEntry> entries, CancellationToken ct = default)
    {
        Started.TrySetResult();

        if (Hold != null)
        {
            await Hold.Task;
        }

        if (FailAfterWrites >= 0 && _writes >= FailAfterWrites)
        {
            throw new IOException("Storage is not reachable (test).");
        }

        _writes++;
        await inner.WriteAsync(entries, ct);
    }

    public Task ProbeAsync(CancellationToken ct = default) => inner.ProbeAsync(ct);
    public Task<LogPage<TicketLogRow>> ReadTicketAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) => inner.ReadTicketAsync(taskId, pageSize, continuation, ct);
    public Task<LogPage<SystemLogRow>> ReadSystemAsync(SystemLogQuery query, string? continuation, CancellationToken ct = default) => inner.ReadSystemAsync(query, continuation, ct);
    public Task<LogPage<AiLogRow>> ReadAiAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) => inner.ReadAiAsync(taskId, pageSize, continuation, ct);
    /// <summary>When true, consent records cannot be written.</summary>
    public bool FailConsent { get; set; }
    public List<ConsentRecord> Consents { get; } = new();

    public async Task WriteConsentAsync(ConsentRecord record, CancellationToken ct = default)
    {
        if (FailConsent)
        {
            throw new IOException("Storage is not reachable (test).");
        }

        await inner.WriteConsentAsync(record, ct);
        Consents.Add(record);
    }
    public Task DeleteTicketAsync(int taskId, CancellationToken ct = default) => inner.DeleteTicketAsync(taskId, ct);
    public Task<long> CountLegacyAsync(LogTable table, CancellationToken ct = default) => inner.CountLegacyAsync(table, ct);
}
