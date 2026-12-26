using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace ADefHelpDeskWebApp.Tests;

[Collection("sql")]
public class PlatformTests(SqlServerFixture sql)
{
    private static async Task<T> ScalarAsync<T>(string db, string query)
    {
        await using var conn = new SqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(query, conn);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
    }

    private static async Task ExecAsync(string db, string query)
    {
        await using var conn = new SqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(query, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Old log rows in a 05.00.00 database, with local times one minute apart.</summary>
    private static async Task<int> AddOldLogsAsync(string db, int ticketRows, int systemRows, DateTime firstLocal)
    {
        var ticket = TestData.AddTicket(db);
        string start = firstLocal.ToString("yyyy-MM-ddTHH:mm:ss");

        await ExecAsync(db, $@"
;WITH n AS (SELECT TOP ({ticketRows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT INTO ADefHelpDesk_Log (TaskID, LogDescription, DateCreated, UserID)
SELECT {ticket.TaskId}, CONCAT('ticket log ', i), DATEADD(MINUTE, i, '{start}'), -1 FROM n;
;WITH n AS (SELECT TOP ({systemRows}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
INSERT INTO ADefHelpDesk_SystemLog (LogType, LogMessage, UserName, CreatedDate)
SELECT 'Test', CONCAT('system log ', i), 'tester', DATEADD(MINUTE, i, '{start}') FROM n;");

        return ticket.TaskId;
    }

    private static async Task<bool> TableExistsAsync(string db, string table) =>
        await ScalarAsync<int>(db, $"SELECT CASE WHEN OBJECT_ID('{table}') IS NULL THEN 0 ELSE 1 END") == 1;

    [Fact]
    public async Task Log_calls_survive_storage_outage()
    {
        string db = await sql.CreateDatabaseAsync();
        var ticket = TestData.AddTicket(db);

        LogQueue.Reset();
        var storage = TestHost.Storage(TestHost.DeadStorage);
        var store = new TableLogStore(storage);
        var worker = new LogQueueWorker(store, NullLogger<LogQueueWorker>.Instance);

        // Storage is down: the ticket still opens (viewing a ticket writes a log)
        var opened = TaskController.GetTask(new DTOTask { taskId = ticket.TaskId, ticketPassword = ticket.TicketPassword }, -1, false, db, "", false);
        Assert.Equal(ticket.TaskId, opened.taskId);
        Log.InsertSystemLog(db, "Test", "tester", "written during the outage");

        Assert.False(await worker.FlushOnceAsync(CancellationToken.None));
        Assert.Equal(2, LogQueue.Count);

        // Storage is back: the rows arrive
        storage.ConnectionString = sql.StorageConnection;
        Assert.True(await worker.FlushOnceAsync(CancellationToken.None));
        Assert.Equal(0, LogQueue.Count);

        var ticketLog = await store.ReadTicketAsync(ticket.TaskId, 10, null);
        Assert.Single(ticketLog.Rows);
        Assert.Contains("viewed ticket", ticketLog.Rows[0].Description);

        var systemLog = await store.ReadSystemAsync(new SystemLogQuery(null, null, null, null), null);
        Assert.Single(systemLog.Rows);
        Assert.Equal("written during the outage", systemLog.Rows[0].Message);
    }

    [Fact]
    public async Task Log_queue_drops_the_oldest_when_full()
    {
        LogQueue.Reset();
        for (int i = 0; i < LogQueue.Capacity + 5; i++)
        {
            Log.InsertSystemLog("", "Test", "", "row " + i);
        }

        Assert.Equal(LogQueue.Capacity, LogQueue.Count);
        Assert.Equal(5, LogQueue.TakeDroppedCount());
        LogQueue.Reset();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Logs_read_newest_first()
    {
        var store = new TableLogStore(TestHost.Storage(sql.StorageConnection));
        var first = new DateTime(2026, 1, 20, 12, 0, 0, DateTimeKind.Utc);
        var entries = new List<LogEntry>();

        // 30 rows, ten days apart: they cross several months
        for (int i = 0; i < 30; i++)
        {
            entries.Add(new SystemLogEntry(i % 2 == 0 ? "Even" : "Odd", "tester", "message " + i, first.AddDays(i * 3)));
            entries.Add(new TicketLogEntry(77, 5, "", "ticket " + i, first.AddDays(i * 3)));
        }

        await store.WriteAsync(entries);

        // System log: newest first, in pages, with a continuation
        var seen = new List<SystemLogRow>();
        string? continuation = null;
        int pages = 0;
        do
        {
            var page = await store.ReadSystemAsync(new SystemLogQuery(null, null, null, null, 7), continuation);
            seen.AddRange(page.Rows);
            continuation = page.Continuation;
            pages++;
        } while (continuation != null);

        Assert.Equal(30, seen.Count);
        Assert.Equal(5, pages);
        Assert.Equal(Enumerable.Range(0, 30).Reverse().Select(i => "message " + i), seen.Select(x => x.Message));

        // Filters: type, text, dates
        var odd = await store.ReadSystemAsync(new SystemLogQuery(null, null, "Odd", null, 100), null);
        Assert.Equal(15, odd.Rows.Count);

        var text = await store.ReadSystemAsync(new SystemLogQuery(null, null, null, "MESSAGE 2", 100), null);
        Assert.Equal(new[] { "message 29", "message 28", "message 27", "message 26", "message 25", "message 24", "message 23", "message 22", "message 21", "message 20", "message 2" }, text.Rows.Select(x => x.Message));

        var range = await store.ReadSystemAsync(new SystemLogQuery(first.AddDays(9), first.AddDays(15), null, null, 100), null);
        Assert.Equal(new[] { "message 5", "message 4", "message 3" }, range.Rows.Select(x => x.Message));

        // Ticket log
        var ticket = await store.ReadTicketAsync(77, 4, null);
        Assert.Equal(new[] { "ticket 29", "ticket 28", "ticket 27", "ticket 26" }, ticket.Rows.Select(x => x.Description));
        var next = await store.ReadTicketAsync(77, 4, ticket.Continuation);
        Assert.Equal("ticket 25", next.Rows[0].Description);

        // Deleting a ticket's log
        await store.DeleteTicketAsync(77);
        Assert.Empty((await store.ReadTicketAsync(77, 10, null)).Rows);
    }

    [Fact]
    public async Task Migration_is_repeatable()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");
        int taskId = await AddOldLogsAsync(db, 2500, 1200, new DateTime(2024, 6, 1, 8, 0, 0));
        var storage = TestHost.Storage(sql.StorageConnection);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");

        // First run stops midway (storage fails after two blocks)
        var faulty = new FaultyLogStore(new TableLogStore(storage)) { FailAfterWrites = 2 };
        var stopped = await TestHost.Runner(db, storage, faulty).PrepareAndCopyAsync(storage.ConnectionString, zone, null, CancellationToken.None);
        Assert.False(stopped.Ok);
        Assert.Equal("Copy", stopped.FailedStep);
        Assert.Equal("05.90.00", UpgradeGate.DatabaseVersion(db));

        // Run again, twice: no loss, no duplicates
        var runner = TestHost.Runner(db, storage);
        Assert.True((await runner.PrepareAndCopyAsync(null, zone, null, CancellationToken.None)).Ok);
        Assert.True((await runner.PrepareAndCopyAsync(null, zone, null, CancellationToken.None)).Ok);

        var store = new TableLogStore(storage);
        Assert.Equal(2500, await store.CountLegacyAsync(LogTable.TicketLog));
        Assert.Equal(1200, await store.CountLegacyAsync(LogTable.SystemLog));

        int rows = 0;
        string? continuation = null;
        do
        {
            var page = await store.ReadTicketAsync(taskId, 1000, continuation);
            rows += page.Rows.Count;
            continuation = page.Continuation;
        } while (continuation != null);
        Assert.Equal(2500, rows);

        // Times were converted from the chosen zone: 08:01 Pacific daylight time is 15:01 UTC
        var oldest = await store.ReadSystemAsync(new SystemLogQuery(null, new DateTime(2024, 6, 1, 15, 1, 30, DateTimeKind.Utc), null, null), null);
        Assert.Single(oldest.Rows);
        Assert.Equal("system log 1", oldest.Rows[0].Message);
        Assert.Equal(new DateTime(2024, 6, 1, 15, 1, 0, DateTimeKind.Utc), oldest.Rows[0].CreatedUtc);

        // The SQL tables are dropped only at the end, and only with the backup confirmed
        Assert.True(await TableExistsAsync(db, "ADefHelpDesk_Log"));
        var refused = await runner.DropSqlLogsAsync(false, CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Equal("Backup", refused.FailedStep);
        Assert.True(await TableExistsAsync(db, "ADefHelpDesk_SystemLog"));

        Assert.True((await runner.DropSqlLogsAsync(true, CancellationToken.None)).Ok);
        Assert.Equal("06.00.00", UpgradeGate.DatabaseVersion(db));
        Assert.False(await TableExistsAsync(db, "ADefHelpDesk_Log"));
        Assert.False(await TableExistsAsync(db, "ADefHelpDesk_SystemLog"));
    }

    [Fact]
    public async Task Migration_failure_keeps_sql_logs()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");
        await AddOldLogsAsync(db, 1500, 10, new DateTime(2025, 1, 1, 8, 0, 0));
        var storage = TestHost.Storage(sql.StorageConnection);

        // Storage stops during the copy
        var faulty = new FaultyLogStore(new TableLogStore(storage)) { FailAfterWrites = 1 };
        var runner = TestHost.Runner(db, storage, faulty);
        var result = await runner.PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("05.90.00", UpgradeGate.DatabaseVersion(db));
        Assert.Equal(1500, await ScalarAsync<int>(db, "SELECT COUNT(*) FROM ADefHelpDesk_Log"));
        Assert.Equal(10, await ScalarAsync<int>(db, "SELECT COUNT(*) FROM ADefHelpDesk_SystemLog"));

        // The last step refuses, because the copy is not complete
        var drop = await runner.DropSqlLogsAsync(true, CancellationToken.None);
        Assert.False(drop.Ok);
        Assert.Equal("Check", drop.FailedStep);
        Assert.True(await TableExistsAsync(db, "ADefHelpDesk_Log"));
    }

    [Fact]
    public async Task Bad_storage_changes_nothing()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");
        var storage = TestHost.Storage(null);

        var none = await TestHost.Runner(db, storage).PrepareAndCopyAsync("", TimeZoneInfo.Utc, null, CancellationToken.None);
        Assert.Equal("Storage", none.FailedStep);

        var dead = await TestHost.Runner(db, storage).PrepareAndCopyAsync(TestHost.DeadStorage, TimeZoneInfo.Utc, null, CancellationToken.None);
        Assert.Equal("Storage", dead.FailedStep);

        Assert.Equal("05.00.00", UpgradeGate.DatabaseVersion(db));
    }

    [Fact]
    public async Task Resume_keeps_time_zone()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");
        var storage = TestHost.Storage(sql.StorageConnection);
        var pacific = TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time");
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        // 1,100 ordinary rows, then one time the clock skipped and one that happened twice
        await AddOldLogsAsync(db, 1100, 1, new DateTime(2024, 6, 1, 8, 0, 0));
        await ExecAsync(db, @"
INSERT INTO ADefHelpDesk_SystemLog (LogType, LogMessage, UserName, CreatedDate) VALUES ('Test', 'skipped', 'tester', '2024-03-10T02:30:00');
INSERT INTO ADefHelpDesk_SystemLog (LogType, LogMessage, UserName, CreatedDate) VALUES ('Test', 'repeated', 'tester', '2024-11-03T01:30:00');");

        // Stop midway with the first zone
        var faulty = new FaultyLogStore(new TableLogStore(storage)) { FailAfterWrites = 1 };
        Assert.False((await TestHost.Runner(db, storage, faulty).PrepareAndCopyAsync(storage.ConnectionString, pacific, null, CancellationToken.None)).Ok);

        // Resume with another zone: the first zone is kept
        var runner = TestHost.Runner(db, storage);
        Assert.True((await runner.PrepareAndCopyAsync(null, eastern, null, CancellationToken.None)).Ok);
        Assert.Equal(pacific.Id, await SettingsTable.GetAsync(db, LogMigrator.ZoneSetting));

        // Distinct ids equal the source
        var store = new TableLogStore(storage);
        Assert.Equal(1100, await store.CountLegacyAsync(LogTable.TicketLog));
        Assert.Equal(3, await store.CountLegacyAsync(LogTable.SystemLog));

        var rows = (await store.ReadSystemAsync(new SystemLogQuery(null, null, null, null), null)).Rows;
        // 02:30 never existed on 10 March 2024: moved forward one hour to 03:30 PDT = 10:30 UTC
        Assert.Equal(new DateTime(2024, 3, 10, 10, 30, 0, DateTimeKind.Utc), rows.Single(x => x.Message == "skipped").CreatedUtc);
        // 01:30 happened twice on 3 November 2024: read as standard time, PST = 09:30 UTC
        Assert.Equal(new DateTime(2024, 11, 3, 9, 30, 0, DateTimeKind.Utc), rows.Single(x => x.Message == "repeated").CreatedUtc);
    }

    [Fact]
    public async Task Two_upgrades_cannot_run()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");
        await AddOldLogsAsync(db, 10, 10, new DateTime(2025, 1, 1, 8, 0, 0));
        var storage = TestHost.Storage(sql.StorageConnection);

        // The first upgrade waits inside the copy
        var slow = new FaultyLogStore(new TableLogStore(storage)) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var first = TestHost.Runner(db, storage, slow).PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None);
        await slow.Started.Task;

        var second = await TestHost.Runner(db, storage).PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None);
        Assert.False(second.Ok);
        Assert.Equal("Lock", second.FailedStep);

        var secondDrop = await TestHost.Runner(db, storage).DropSqlLogsAsync(true, CancellationToken.None);
        Assert.Equal("Lock", secondDrop.FailedStep);

        slow.Hold.SetResult();
        Assert.True((await first).Ok);

        // The lock is free again
        Assert.True((await TestHost.Runner(db, storage).DropSqlLogsAsync(true, CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Fresh_install_reaches_6()
    {
        string db = await sql.CreateEmptyDatabaseAsync();
        var storage = TestHost.Storage(sql.StorageConnection);
        var runner = TestHost.Runner(db, storage);

        Assert.True((await runner.PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None)).Ok);
        Assert.Equal("05.90.00", UpgradeGate.DatabaseVersion(db));

        // No logs, so no backup question
        Assert.False(await runner.HasSqlLogRowsAsync());
        Assert.True((await runner.DropSqlLogsAsync(false, CancellationToken.None)).Ok);

        Assert.Equal("06.00.00", UpgradeGate.DatabaseVersion(db));
        Assert.False(await TableExistsAsync(db, "ADefHelpDesk_Log"));
        Assert.False(await TableExistsAsync(db, "ADefHelpDesk_SystemLog"));
        Assert.True(await TableExistsAsync(db, "ADefHelpDesk_KbPage"));
        Assert.Equal(storage.ConnectionString, await SettingsTable.GetAsync(db, LogStorageSettings.SettingName));

        // Running everything again changes nothing
        Assert.True((await runner.PrepareAndCopyAsync(null, TimeZoneInfo.Utc, null, CancellationToken.None)).Ok);
        Assert.Equal("06.00.00", UpgradeGate.DatabaseVersion(db));
    }

    [Fact]
    public async Task Pending_upgrade_blocks_the_site()
    {
        string db = await sql.CreateDatabaseAsync("05.00.00");

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", db);
            builder.UseSetting("ConnectionStrings:LogTables", sql.StorageConnection);
        });

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // APIs are blocked
        var api = await client.PostAsync("/api/V1/GetCurrentVersion", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, api.StatusCode);
        var files = await client.PostAsync("/api/Files/ReturnFile", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, files.StatusCode);

        // Ticket pages show the notice; the wizard (home page) and sign-in work
        string tickets = await client.GetStringAsync("/tickets");
        Assert.Contains("Upgrade in progress", tickets);

        string home = await client.GetStringAsync("/");
        Assert.DoesNotContain("Upgrade in progress", home);
        Assert.Contains("Install Upgrade Wizard", home);

        var signIn = await client.GetAsync("/Identity/Account/Login");
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);

        // The upgrade package endpoint is gone: no controller route answers it
        var endpoints = factory.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .SelectMany(x => x.Endpoints).Select(x => x.DisplayName ?? "");
        Assert.DoesNotContain(endpoints, x => x.Contains("UploadUpgrader", StringComparison.OrdinalIgnoreCase));

        // After the upgrade the same site answers
        var storage = new FixedLogStorageSettings(sql.StorageConnection, "ADefHelpDesk");
        var runner = TestHost.Runner(db, storage);
        Assert.True((await runner.PrepareAndCopyAsync(sql.StorageConnection, TimeZoneInfo.Utc, null, CancellationToken.None)).Ok);
        Assert.True((await runner.DropSqlLogsAsync(true, CancellationToken.None)).Ok);
        await Task.Delay(3500);

        var after = await client.PostAsync("/api/Files/ReturnFile", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, after.StatusCode);
    }
}
