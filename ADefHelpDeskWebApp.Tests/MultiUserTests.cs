using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Staff;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>Several people working on the same tickets, drafts and users.</summary>
[Collection("sql")]
public class MultiUserTests(SqlServerFixture sql)
{
    private const string WithDraft = """{"reply":"I wrote a draft.","draft":{"subject":"Your sync","bodyMarkdown":"Text from the AI."},"proposal":null}""";

    /// <summary>A ticket the AI still chats about.</summary>
    private async Task<(NextGenHarness H, HelpDeskActor Staff, int TaskId)> ChattingAsync()
    {
        var h = await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync();
        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync.");
        h.Ai.OnAnswer = _ => FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        h.Ai.OnStaff = _ => FakeChatClient.Text(WithDraft);
        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");
        return (h, await h.Actor(h.StaffUser), start.TaskId!.Value);
    }

    private static Task<List<AdefHelpDeskAiDraft>> Drafts(NextGenHarness h, int taskId) =>
        h.QueryAsync(c => c.AdefHelpDeskAiDraft.AsNoTracking().Where(x => x.TaskId == taskId).OrderBy(x => x.DraftId).ToListAsync());

    private static Task<int> AiReplies(NextGenHarness h, int taskId) =>
        h.QueryAsync(c => c.AdefHelpDeskTaskDetails.CountAsync(x => x.TaskId == taskId && x.DetailType == DetailTypes.AiStaff && x.Description.Contains("I wrote a draft")));

    // ---- Tickets ----------------------------------------------------------------

    [Fact]
    public async Task An_unknown_ticket_is_not_found_and_estimates_keep_their_time()
    {
        string db = await sql.CreateDatabaseAsync();
        var admin = TestData.AddUser(db, "admin", superUser: true);
        var customer = TestData.AddUser(db, "customer");

        Assert.Equal(-1, TaskController.GetTask(new DTOTask { taskId = 999999, ticketPassword = "" }, customer.UserId, false, db, customer.Username, true).taskId);
        Assert.Equal(-1, TaskController.GetTask(new DTOTask { taskId = 999999, ticketPassword = "" }, admin.UserId, true, db, admin.Username, true).taskId);

        int id = TestData.AddTicket(db, customer.UserId).TaskId;
        var start = new DateTime(2027, 1, 5, 14, 30, 0);

        await using (var context = SqlServerFixture.Context(db))
        {
            var row = await context.AdefHelpDeskTasks.SingleAsync(x => x.TaskId == id);
            row.EstimatedStart = start;
            row.EstimatedCompletion = start.AddHours(2);
            await context.SaveChangesAsync();
        }

        var task = TaskController.GetTask(new DTOTask { taskId = id, ticketPassword = "" }, admin.UserId, true, db, admin.Username, true);
        Assert.Equal(start, DateTime.Parse(task.estimatedStart));
        Assert.Equal(start.AddHours(2), DateTime.Parse(task.estimatedCompletion));
    }

    [Theory]
    [InlineData(DetailTypes.AiStaff, DetailTypes.AiStaff)]
    [InlineData(DetailTypes.Hidden, DetailTypes.Visible)]
    public async Task Messages_between_staff_and_the_ai_can_never_be_made_visible(string before, string after)
    {
        string db = await sql.CreateDatabaseAsync();
        var admin = TestData.AddUser(db, "admin", superUser: true);
        var ticket = TestData.AddTicket(db);
        int id = ticket.TaskId;
        int detailId = TestData.AddDetail(db, id, before, "private", admin.UserId).DetailId;

        var detail = new DTOTaskDetail
        {
            detailId = detailId, detailType = DetailTypes.Visible, description = "edited", startTime = "", stopTime = "",
            colDTOAttachment = new List<DTOAttachment>(), sendEmails = false,
        };
        var result = new UploadTaskController(TestHost.Config(db), new FakeEnvironment(), new HttpContextAccessor()).InsertUpdateTaskDetailMethod(
            db, "https://helpdesk.example.test", TestPaths.ContentRoot, new DTOTask { taskId = id, ticketPassword = ticket.TicketPassword, sendEmails = false, colDTOTaskDetail = new List<DTOTaskDetail> { detail } },
            null, admin.Username, admin.UserId, true, true, admin.Username, true);

        Assert.True(result.isSuccess, result.message);
        await using var context = SqlServerFixture.Context(db);
        var saved = await context.AdefHelpDeskTaskDetails.SingleAsync(x => x.DetailId == detailId);
        Assert.Equal("edited", saved.Description);
        Assert.Equal(after, saved.DetailType);
    }

    // ---- Users ------------------------------------------------------------------

    [Fact]
    public async Task Every_user_is_on_exactly_one_page()
    {
        string db = await sql.CreateDatabaseAsync();
        // All have the last name "Test"
        var ids = Enumerable.Range(0, 25).Select(x => TestData.AddUser(db, "user" + x).UserId).ToList();

        var pages = Enumerable.Range(0, 3).Select(page => UserManagerController.SearchUsersMethod(
            new SearchParameters { searchString = "", rowsPerPage = 10, pageNumber = page }, db)).ToList();

        Assert.Equal([10, 10, 5], pages.Select(x => x.userList.Count));
        Assert.All(pages, x => Assert.Equal(25, x.totalRows));
        Assert.Equal(ids, pages.SelectMany(x => x.userList).Select(x => x.userId));
    }

    [Theory]
    [InlineData("slow")]
    [InlineData("missing")]
    [InlineData("fails")]
    [InlineData("throws")]
    public async Task Deleting_a_user_waits_for_the_sign_in_account(string account)
    {
        string db = await sql.CreateDatabaseAsync();
        var admin = TestData.AddUser(db, "admin", superUser: true);
        var user = TestData.AddUser(db, "leaver");
        var store = new FakeUserStore(account);
        using var manager = new UserManager<ApplicationUser>(store, null!, null!, [], [], null!, new IdentityErrorDescriber(), null!, null!);

        string result = await UserManagerController.DeleteUserAsync(user.UserId, manager, db, admin.Username);

        await using var context = SqlServerFixture.Context(db);
        bool rowLeft = await context.AdefHelpDeskUsers.AnyAsync(x => x.UserId == user.UserId);

        if (account is "slow" or "missing")
        {
            Assert.Equal("", result);
            Assert.False(rowLeft);
            Assert.Equal(account == "slow", store.Deleted);
        }
        else
        {
            // Nothing is half deleted, and the administrator is told
            Assert.Contains("was not deleted", result);
            Assert.Contains("test reason", result);
            Assert.True(rowLeft);
        }
    }

    private sealed class FakeUserStore(string account) : IUserStore<ApplicationUser>
    {
        public bool Deleted { get; private set; }

        public Task<ApplicationUser?> FindByNameAsync(string name, CancellationToken ct) =>
            Task.FromResult(account == "missing" ? null : new ApplicationUser { UserName = name });

        public async Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct)
        {
            await Task.Delay(500, ct);

            if (account == "throws")
            {
                throw new IOException("test reason");
            }

            Deleted = account == "slow";
            return Deleted ? IdentityResult.Success : IdentityResult.Failed(new IdentityError { Description = "test reason" });
        }

        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public void Dispose() { }
    }

    // ---- Drafts -----------------------------------------------------------------

    [Fact]
    public async Task Sending_an_answer_takes_the_ticket_over_from_the_ai()
    {
        var (h, staff, id) = await ChattingAsync();
        await h.Staff.SendAsync(staff, id, "Tell them to restart.", []);
        Assert.Equal(AiTicketState.Chatting, (await h.AiTicket(id)).State);

        var draft = Assert.Single(await Drafts(h, id));
        Assert.True((await h.Staff.ApproveDraftAsync(staff, draft.DraftId, false, draft.RowVer)).Ok);

        Assert.Equal(AiTicketState.Escalated, (await h.AiTicket(id)).State);
        // The answer is the only email
        Assert.Equal("draft-" + draft.DraftId, Assert.Single(await h.QueryAsync(c => c.AdefHelpDeskOutbox.Where(x => x.TaskId == id).Select(x => x.DedupeKey).ToListAsync())));
    }

    [Fact]
    public async Task Two_answers_at_once_leave_one_open_draft()
    {
        var (h, staff, id) = await ChattingAsync();
        var admin = await h.Actor(h.Admin);

        // Both answers arrive at the same moment
        using var together = new Barrier(2);
        h.Ai.OnStaff = _ => { together.SignalAndWait(TimeSpan.FromSeconds(20)); return FakeChatClient.Text(WithDraft); };

        for (int round = 1; round <= 5; round++)
        {
            await Task.WhenAll(
                Task.Run(() => h.Staff.SendAsync(staff, id, "one", [])),
                Task.Run(() => h.Staff.SendAsync(admin, id, "two", [])));

            var open = Assert.Single(await Drafts(h, id), x => x.State == DraftState.Draft);
            Assert.Equal(round * 2, await AiReplies(h, id));
            Assert.True(await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiDraft SET State = 'Discarded' WHERE DraftID = {0}", open.DraftId)) == 1);
        }
    }

    [Theory]
    [InlineData("saved")]
    [InlineData("sent")]
    public async Task A_draft_that_changes_while_the_ai_answers_is_handled(string change)
    {
        var (h, _, id) = await ChattingAsync();
        var admin = await h.Actor(h.Admin);
        int first = (await h.Staff.SendAsync(await h.Actor(h.StaffUser), id, "one", [])).DraftId!.Value;

        // The change lands after the service read the draft and before it writes it
        bool done = false;
        var hook = new BeforeCommand("UPDATE [ADefHelpDesk_AiDraft]", () =>
        {
            if (done) { return; }
            done = true;
            string set = change == "sent" ? "State = 'Approved'" : "BodyMarkdown = 'Typed by a person.'";
            using var conn = new SqlConnection(h.Db);
            conn.Open();
            using var cmd = new SqlCommand($"UPDATE ADefHelpDesk_AiDraft SET {set} WHERE DraftID = {first}", conn);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        });
        var service = new StaffAssistService(new HookedDbFactory(h.Db, hook), h.Settings, h.Clients, h.Kb, h.AiLog, h.Config);
        h.Ai.OnStaff = _ => FakeChatClient.Text(WithDraft.Replace("Text from the AI.", "Second text."));

        var turn = await service.SendAsync(admin, id, "two", []);

        Assert.True(done);
        Assert.Equal(2, await AiReplies(h, id));
        var drafts = await Drafts(h, id);
        Assert.Equal("Second text.", Assert.Single(drafts, x => x.State == DraftState.Draft).BodyMarkdown);

        if (change == "sent")
        {
            // The record of the email that left is not touched
            Assert.Equal(2, drafts.Count);
            Assert.Equal("Text from the AI.", drafts.Single(x => x.DraftId == first).BodyMarkdown);
            Assert.NotEqual(first, turn.DraftId);
        }
        else
        {
            Assert.Equal(first, Assert.Single(drafts).DraftId);
        }
    }

    [Fact]
    public async Task Staff_are_told_when_the_ticket_could_not_be_resolved()
    {
        var (h, staff, id) = await ChattingAsync();
        await h.Staff.SendAsync(staff, id, "one", []);
        var draft = Assert.Single(await Drafts(h, id));

        var hook = new BeforeCommand("UPDATE ADefHelpDesk_Tasks SET Status", () =>
        {
            using var conn = new SqlConnection(h.Db);
            conn.Open();
            using var cmd = new SqlCommand($"UPDATE ADefHelpDesk_Tasks SET Status = 'On Hold' WHERE TaskID = {id}", conn);
            cmd.ExecuteNonQuery();
        });
        var service = new StaffAssistService(new HookedDbFactory(h.Db, hook), h.Settings, h.Clients, h.Kb, h.AiLog, h.Config);

        var result = await service.ApproveDraftAsync(staff, draft.DraftId, true, draft.RowVer);

        Assert.True(result.Ok);
        Assert.Contains("not resolved", result.Message ?? "");
        Assert.Equal("On Hold", (await h.Ticket(id)).Status);
    }

    /// <summary>Runs code just before the first matching SQL command, as a second person would.</summary>
    private sealed class BeforeCommand(string text, Action action) : DbCommandInterceptor
    {
        private void Check(DbCommand command) { if (command.CommandText.Contains(text)) { action(); } }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData e, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData e, InterceptionResult<int> result, CancellationToken ct = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class HookedDbFactory(string connection, IInterceptor hook) : IDbContextFactory<ADefHelpDeskContext>
    {
        public ADefHelpDeskContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<ADefHelpDeskContext>().UseSqlServer(connection).AddInterceptors(hook).Options);
    }
}
