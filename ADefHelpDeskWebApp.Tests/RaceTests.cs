using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Models.DataContext;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Sockets;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>Things that happen at the same moment, or half fail, and must not lose, repeat or expose anything.</summary>
[Collection("sql")]
public class RaceTests(SqlServerFixture sql)
{
    private async Task<NextGenHarness> NewAsync()
    {
        var h = await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync();
        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync.");
        h.Ai.OnAnswer = _ => FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        return h;
    }

    private static async Task<int> ChatAsync(NextGenHarness h)
    {
        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");
        Assert.Equal(TurnStatus.Answered, start.Status);
        return start.TaskId!.Value;
    }

    private static async Task<List<string>> MessagesAsync(NextGenHarness h, int taskId, MessageAuthor author) =>
        await h.QueryAsync(c => (from side in c.AdefHelpDeskAiTicketDetail
                                 join detail in c.AdefHelpDeskTaskDetails on side.DetailId equals detail.DetailId
                                 where detail.TaskId == taskId && side.Author == (byte)author
                                 orderby detail.DetailId
                                 select detail.Description).ToListAsync());

    // ---- Conversations -----------------------------------------------------------

    [Theory]
    [InlineData("solve", true)]
    [InlineData("solve", false)]
    [InlineData("escalate", true)]
    [InlineData("escalate", false)]
    public async Task An_answer_that_comes_too_late_is_thrown_away(string change, bool answered)
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        int id = await ChatAsync(h);

        // The conversation ends while the AI is thinking about the second message
        h.Ai.OnAnswer = _ =>
        {
            Assert.True(Task.Run(() => change == "solve"
                ? h.Conversations.SolveAsync(customer, id)
                : h.Conversations.EscalateAsync(customer, id, EscalateReason.CustomerAsked)).GetAwaiter().GetResult());

            return answered ? FakeChatClient.Text(NextGenHarness.AnswerFromSync) : throw new InvalidOperationException("provider down");
        };

        var late = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "still broken");

        var ai = await h.AiTicket(id);
        Assert.Equal(change == "solve" ? AiTicketState.Solved : AiTicketState.Escalated, ai.State);
        Assert.Equal(TurnStatus.Escalated, late.Status);
        Assert.Contains(change == "solve" ? "marked this as solved" : "#" + id, late.Message);
        Assert.Null(late.AnswerHtml);

        // The question is kept; no answer, no turn and no failure is added
        Assert.Equal(2, (await MessagesAsync(h, id, MessageAuthor.Customer)).Count);
        Assert.Single(await MessagesAsync(h, id, MessageAuthor.Ai));
        Assert.Equal(1, ai.CustomerTurns);
        Assert.Equal(0, ai.FailedTurns);
        Assert.Equal(1, await h.QueryAsync(c => c.AdefHelpDeskAiUsage.SumAsync(x => x.Turns)));
    }

    [Fact]
    public async Task An_answer_whose_claim_ran_out_is_thrown_away()
    {
        var h = await NewAsync();
        int id = await ChatAsync(h);

        // Another request took the turn over, as it may after 120 seconds
        DateTime theirs = DateTime.UtcNow.AddMinutes(5);
        h.Ai.OnAnswer = _ =>
        {
            Task.Run(() => h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiTicket SET BusyUntilUtc = {0} WHERE TaskID = {1}", theirs, id))).GetAwaiter().GetResult();
            return FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        };

        Assert.Equal(TurnStatus.Busy, (await h.Conversations.ReplyAsync(await h.CustomerActor(), id, Guid.NewGuid(), "still broken")).Status);
        Assert.Single(await MessagesAsync(h, id, MessageAuthor.Ai));
        Assert.Equal(theirs, (await h.AiTicket(id)).BusyUntilUtc);
    }

    [Fact]
    public async Task A_reply_during_an_answer_is_not_saved_and_not_lost()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        int id = await ChatAsync(h);
        Guid secondId = Guid.NewGuid();
        TurnResult? second = null;

        h.Ai.OnAnswer = _ =>
        {
            second ??= Task.Run(() => h.Conversations.ReplyAsync(customer, id, secondId, "and my contacts too")).GetAwaiter().GetResult();
            return FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        };

        Assert.Equal(TurnStatus.Answered, (await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "still broken")).Status);
        Assert.Equal(TurnStatus.Busy, second!.Status);
        Assert.Equal(2, (await MessagesAsync(h, id, MessageAuthor.Customer)).Count);

        // Sent again, with the same id: saved, and the AI sees it and answers it
        string seen = "";
        h.Ai.OnAnswer = messages => { seen = string.Join("\n", messages.Select(x => x.Text)); return FakeChatClient.Text(NextGenHarness.AnswerFromSync); };
        Assert.Equal(TurnStatus.Answered, (await h.Conversations.ReplyAsync(customer, id, secondId, "and my contacts too")).Status);
        Assert.Contains("and my contacts too", seen);
        Assert.Equal(3, (await MessagesAsync(h, id, MessageAuthor.Customer)).Count);
        Assert.Equal(3, (await MessagesAsync(h, id, MessageAuthor.Ai)).Count);
        Assert.Null((await h.AiTicket(id)).BusyUntilUtc);
    }

    [Fact]
    public async Task A_message_is_saved_with_its_author_or_not_at_all()
    {
        var h = await NewAsync();
        var ticket = TestData.AddTicket(h.Db);
        Guid clientId = Guid.NewGuid();

        async Task SaveAsync()
        {
            await using var context = h.Factory.CreateDbContext();
            TicketLifecycle.AddMessage(context, ticket.TaskId, 1, MessageAuthor.Customer, MessageThread.Customer, "hello", clientId);
            await TicketLifecycle.SaveMessagesAsync(context, CancellationToken.None);
        }

        await SaveAsync();

        // The second save fails on the unique client message id, so the comment is not left behind either
        await Assert.ThrowsAsync<DbUpdateException>(SaveAsync);
        Assert.Equal(1, await h.QueryAsync(c => c.AdefHelpDeskTaskDetails.CountAsync(x => x.TaskId == ticket.TaskId)));
    }

    // ---- Email -------------------------------------------------------------------

    [Fact]
    public async Task Each_email_is_claimed_when_it_is_sent()
    {
        var h = await NewAsync();

        await h.QueryAsync(async c =>
        {
            for (int i = 0; i < 3; i++)
            {
                await Outbox.AddAsync(c, null, "test-" + i, $"to{i}@example.test", "", "Help", "Subject", "Body");
            }
            return await c.SaveChangesAsync();
        });

        var locked = new List<int>();
        Email.TestSinkAsync = async (_, _, _, _) =>
        {
            locked.Add(await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.LockedUntilUtc != null)));
            return "";
        };

        try
        {
            Assert.Equal(3, await h.Worker.SendOutboxAsync());
        }
        finally
        {
            Email.TestSinkAsync = null;
        }

        Assert.Equal(new[] { 1, 1, 1 }, locked);
        Assert.Equal(3, await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.State == OutboxState.Sent)));
    }

    [Fact]
    public async Task A_mail_server_that_never_answers_is_given_up()
    {
        var h = await NewAsync();
        Assert.True(Email.SendTimeout + TimeSpan.FromSeconds(15) < TimeSpan.FromMinutes(Outbox.LeaseMinutes));

        // It accepts the connection and says nothing
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var general = new GeneralSettings(h.Db);
        general.UpdateSMTPServer(h.Db, "127.0.0.1:" + ((IPEndPoint)silent.LocalEndpoint).Port);
        general.UpdateSMTPFromEmail(h.Db, "help@example.test");

        TimeSpan normal = Email.SendTimeout;
        Email.SendTimeout = TimeSpan.FromSeconds(1);

        try
        {
            string error = await Email.SendMailWithNameAsync(h.Db, "to@example.test", "", "Help", "", "Subject", "Body").WaitAsync(TimeSpan.FromSeconds(25));
            Assert.Contains("did not answer", error);
        }
        finally
        {
            Email.SendTimeout = normal;
            silent.Stop();
        }
    }

    // ---- Logs --------------------------------------------------------------------

    [Fact]
    public async Task One_changed_row_does_not_stop_the_other_ai_logs()
    {
        var h = await NewAsync();
        h.LogStore.FailAfterWrites = 0;
        int first = await ChatAsync(h);
        int second = await ChatAsync(h);

        // The first row changes while its log is being stored
        var slow = new FaultyLogStore(h.TableStore) { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var writer = new AiLogWriter(slow, h.Factory);
        var flush = writer.FlushPendingAsync();
        await slow.Started.Task;
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0} WHERE TaskID = {1}", DateTime.UtcNow, first));
        slow.Hold.SetResult();

        int stored = await flush;
        Assert.NotNull((await h.AiTicket(first)).PendingAiLogJson);
        Assert.Null((await h.AiTicket(second)).PendingAiLogJson);
        Assert.Equal((await h.TableStore.ReadAiAsync(second, 20, null)).Rows.Count, stored);

        // The next round finishes the first
        Assert.True(await writer.FlushPendingAsync() > 0);
        Assert.Null((await h.AiTicket(first)).PendingAiLogJson);
    }

    [Fact]
    public async Task Logs_of_a_deleted_ticket_do_not_come_back()
    {
        LogQueue.Reset();
        var store = new TableLogStore(TestHost.Storage(sql.StorageConnection));
        var worker = new LogQueueWorker(store, NullLogger<LogQueueWorker>.Instance);

        // Writes under way when the ticket is deleted
        var writes = Enumerable.Range(0, 10).Select(_ => Task.Run(() => store.WriteAsync(
            Enumerable.Range(0, 100).Select(i => (LogEntry)new TicketLogEntry(501, 1, "", "row " + i, DateTime.UtcNow)).ToList()))).ToList();
        Log.InsertLog("", 501, 1, "still queued");
        Log.InsertLog("", 502, 1, "another ticket");

        await store.DeleteTicketAsync(501);
        await Task.WhenAll(writes);
        Assert.True(await worker.FlushOnceAsync(CancellationToken.None));
        await store.WriteAsync(new LogEntry[] { new AiLogEntry(501, "answer", "", "", "", "", 0, 0, 0, "answered", DateTime.UtcNow) });

        Assert.Empty((await store.ReadTicketAsync(501, 10, null)).Rows);
        Assert.Empty((await store.ReadAiAsync(501, 10, null)).Rows);
        Assert.Single((await store.ReadTicketAsync(502, 10, null)).Rows);
    }

    /// <summary>Answers system log reads from a script: the rows found by each read, always with more to come.</summary>
    private sealed class ScriptedLog(params int[] found) : ILogStore
    {
        public int Reads;
        private int _row;

        public Task<LogPage<SystemLogRow>> ReadSystemAsync(SystemLogQuery query, string? continuation, CancellationToken ct = default)
        {
            int count = Reads < found.Length ? Math.Min(found[Reads], query.PageSize) : 0;
            Reads++;
            var rows = Enumerable.Range(0, count).Select(_ => new SystemLogRow("Rare", "", "row " + _row++, DateTime.UtcNow, 0)).ToList();
            return Task.FromResult(new LogPage<SystemLogRow>(rows, "more"));
        }

        public Task ProbeAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task WriteAsync(IReadOnlyList<LogEntry> entries, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LogPage<TicketLogRow>> ReadTicketAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LogPage<AiLogRow>> ReadAiAsync(int taskId, int pageSize, string? continuation, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WriteConsentAsync(ConsentRecord record, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteTicketAsync(int taskId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<long> CountLegacyAsync(LogTable table, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Skipping_log_pages_counts_only_rows_that_match()
    {
        var query = new SystemLogQuery(null, null, "Rare", null, 5);

        // Two reads look at thousands of rows and match nothing. Page 1 still starts at the sixth match.
        var log = new ScriptedLog(0, 3, 0, 2, 5);
        var page = await SystemLogController.SystemLogsMethodAsync(log, query, "", 1);
        Assert.Equal("", page.errorMessage);
        Assert.Equal(new[] { "row 5", "row 6", "row 7", "row 8", "row 9" }, page.SystemLogList.Select(x => x.LogMessage));

        // Nothing ever matches: it stops, and says so
        var endless = new ScriptedLog();
        var none = await SystemLogController.SystemLogsMethodAsync(endless, query, "", 1);
        Assert.Contains("too far back", none.errorMessage);
        Assert.Empty(none.SystemLogList);
        Assert.InRange(endless.Reads, 1, 50);
    }

    // ---- Settings ----------------------------------------------------------------

    [Fact]
    public async Task Testing_a_connection_never_switches_the_mode()
    {
        var h = await NewAsync();
        var admin = await h.Actor(h.Admin);
        var service = new NextGenAdminService(h.Settings, new NextGenReadiness(h.Settings, h.Factory, h.TableStore, h.Config), h.Clients, h.Kb, h.Config, new AiModelCatalog());

        // Read from the database, as another server would
        async Task<NextGenOptions> StoredAsync() => await new NextGenSettings(h.Config).GetAsync();
        var duringTest = new List<(bool Enabled, string Model)>();

        void Look()
        {
            var now = Task.Run(StoredAsync).GetAwaiter().GetResult();
            duringTest.Add((now.Enabled, now.Ai.Model));
        }

        // A model that fails: not saved
        var model = await service.GetAsync(admin);
        model.AiModel = "bad-model";
        h.Ai.OnOther = _ => { Look(); return FakeChatClient.Text("Hello"); };
        var failed = await service.TestAiAsync(admin, model);
        Assert.False(failed.Ok);
        Assert.Contains("not saved", failed.Message);
        Assert.Equal("test-model", (await StoredAsync()).Ai.Model);

        // A model that passes: saved and remembered as tested
        model.AiModel = "good-model";
        model.NewAiApiKey = "new-key";
        h.Ai.OnOther = messages =>
        {
            Look();
            return FakeChatClient.ToolResults(messages) == 0
                ? FakeChatClient.Call("get_test_code")
                : FakeChatClient.Text("The code is " + messages.SelectMany(x => x.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().Last().Result);
        };
        var passed = await service.TestAiAsync(admin, model);
        Assert.True(passed.Ok, passed.Message);

        var after = await StoredAsync();
        Assert.Equal("good-model", after.Ai.Model);
        Assert.Equal("new-key", after.Ai.ApiKey);
        Assert.True(after.AiTested);
        Assert.True(after.Enabled);

        // Customers kept the mode and the working model all along
        Assert.NotEmpty(duringTest);
        Assert.All(duringTest, x => Assert.Equal((true, "test-model"), x));
    }

    [Fact]
    public async Task The_saved_key_only_goes_to_the_connection_it_was_saved_for()
    {
        var h = await NewAsync();
        var admin = await h.Actor(h.Admin);
        var provider = new AiModelCatalogTests.Provider();
        var service = new NextGenAdminService(h.Settings, new NextGenReadiness(h.Settings, h.Factory, h.TableStore, h.Config), h.Clients, h.Kb, h.Config, new AiModelCatalog(provider));

        var model = await service.GetAsync(admin);
        Assert.Equal(new[] { "model-a" }, (await service.ListModelsAsync(admin, model, false)).Models);
        Assert.Equal("Bearer test-key", provider.Requests.Single().Headers.GetValues("Authorization").Single());

        // Another endpoint, or another provider: the key must be typed
        model.AiEndpoint = "https://other.example.test";
        Assert.Contains("Enter the API key", (await service.ListModelsAsync(admin, model, false)).Message);
        model.AiEndpoint = "";
        model.AiProvider = AiOptions.Anthropic;
        Assert.Contains("Enter the API key", (await service.ListModelsAsync(admin, model, false)).Message);
        Assert.Single(provider.Requests);

        model.NewAiApiKey = "typed-key";
        Assert.NotEmpty((await service.ListModelsAsync(admin, model, false)).Models);
        Assert.Equal("typed-key", provider.Requests.Last().Headers.GetValues("x-api-key").Single());

        // Nobody else can use it
        var staff = await h.Actor(h.StaffUser);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListModelsAsync(staff, model, false));
    }

    // ---- Attachments -------------------------------------------------------------

    private static Task SetStorageAsync(string db, string connection) => Task.WhenAll(
        SettingsTable.SetAsync(db, "StorageFileType", "AzureStorage"), SettingsTable.SetAsync(db, "AzureStorageConnection", connection));

    private async Task<BlobContainerClient> PublicContainerAsync()
    {
        var container = new BlobServiceClient(sql.StorageConnection).GetBlobContainerClient(FileUtility.FilesContainerName);
        await container.CreateIfNotExistsAsync();
        await container.SetAccessPolicyAsync(PublicAccessType.Blob);
        Assert.Equal(PublicAccessType.Blob, (await container.GetAccessPolicyAsync()).Value.BlobPublicAccess);
        return container;
    }

    [Fact]
    public async Task The_upgrade_closes_the_public_attachment_container()
    {
        // The first script of the upgrade has run: from there on the settings column holds a long connection string
        string db = await sql.CreateDatabaseAsync(UpgradeRunner.PrepareVersion);
        var storage = TestHost.Storage(sql.StorageConnection);
        var container = await PublicContainerAsync();

        // The container cannot be reached: the upgrade says so and is not finished
        await SetStorageAsync(db, TestHost.DeadStorage + "BlobEndpoint=http://127.0.0.1:9/devstoreaccount1;");
        var refused = await TestHost.Runner(db, storage).PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Equal("Attachments", refused.FailedStep);
        Assert.Equal("Attachments", (await TestHost.Runner(db, storage).DropSqlLogsAsync(true, CancellationToken.None)).FailedStep);
        Assert.True(string.CompareOrdinal(UpgradeGate.DatabaseVersion(db), "06.00.00") < 0);

        // It can: private before the upgrade is finished
        await SetStorageAsync(db, sql.StorageConnection);
        var ok = await TestHost.Runner(db, storage).PrepareAndCopyAsync(storage.ConnectionString, TimeZoneInfo.Utc, null, CancellationToken.None);
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal(PublicAccessType.None, (await container.GetAccessPolicyAsync()).Value.BlobPublicAccess);
    }

    [Fact]
    public async Task A_site_that_was_upgraded_before_closes_the_container_when_it_starts()
    {
        var h = await NewAsync();
        var container = await PublicContainerAsync();
        await SetStorageAsync(h.Db, sql.StorageConnection);

        using var cleanup = new SecurityCleanup(h.Factory, new UpgradeGate(h.Config), NullLogger<SecurityCleanup>.Instance);
        await cleanup.StartAsync(CancellationToken.None);
        await cleanup.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(PublicAccessType.None, (await container.GetAccessPolicyAsync()).Value.BlobPublicAccess);
    }
}
