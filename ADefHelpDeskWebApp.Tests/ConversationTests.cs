using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using ADefHelpDeskWebApp.NextGen.Staff;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace ADefHelpDeskWebApp.Tests;

[Collection("sql")]
public class ConversationTests(SqlServerFixture sql)
{
    private async Task<NextGenHarness> NewAsync(bool enabled = true)
    {
        var h = await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync(enabled);
        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync. Your files are not deleted.");
        h.Ai.OnAnswer = FakeChatClient.SearchReadAnswer("sync", "Sync/Reset-sync", NextGenHarness.AnswerFromSync);
        return h;
    }

    private static async Task<int> CountAsync(NextGenHarness h, int taskId, MessageAuthor author, MessageThread thread = MessageThread.Customer) =>
        await h.QueryAsync(c => (from side in c.AdefHelpDeskAiTicketDetail
                                 join detail in c.AdefHelpDeskTaskDetails on side.DetailId equals detail.DetailId
                                 where detail.TaskId == taskId && side.Author == (byte)author && side.Thread == (byte)thread
                                 select side).CountAsync());

    private static UploadTaskController Uploads(NextGenHarness h) => new(h.Config, null!, null!);

    /// <summary>A comment saved the way the ticket page, a password link or the external API saves it.</summary>
    private static DTOTaskDetailResponse Comment(NextGenHarness h, AdefHelpDeskTasks ticket, AdefHelpDeskUsers? user, bool staff, string type = "Comment - Visible")
    {
        var task = new DTOTask
        {
            taskId = ticket.TaskId,
            ticketPassword = ticket.TicketPassword,
            sendEmails = false,
            colDTOTaskDetail = new List<DTOTaskDetail> { new() { detailId = -1, detailType = type, description = "a comment", sendEmails = false, startTime = "", stopTime = "" } },
        };

        return Uploads(h).InsertUpdateTaskDetailMethod(h.Db, "http://localhost/", TestPaths.ContentRoot, task, null!,
            user?.Username ?? "[Unauthenticated]", user?.UserId ?? -1, false, staff, user?.Username ?? "[Unauthenticated]", user != null);
    }

    private static DTOStatus StaffUpdate(NextGenHarness h, AdefHelpDeskTasks ticket, string status, int roleId, bool sendOriginals = true)
    {
        var task = new DTOTask
        {
            taskId = ticket.TaskId, description = ticket.Description, status = status, priority = "Normal", assignedRoleId = roleId,
            requesterUserId = ticket.RequesterUserId, requesterName = ticket.RequesterName, requesterEmail = ticket.RequesterEmail,
            requesterPhone = "", dueDate = "", estimatedStart = "", estimatedCompletion = "", sendEmails = false,
            originalStatus = sendOriginals ? ticket.Status : null,
            originalAssignedRoleId = sendOriginals ? ticket.AssignedRoleId : null,
        };

        return Uploads(h).UpdateTaskMethod(h.Db, "http://localhost/", TestPaths.ContentRoot, task, h.StaffUser.Username, h.StaffUser.UserId, true);
    }

    [Fact]
    public async Task Two_staff_who_save_a_ticket_at_the_same_moment_do_not_overwrite_each_other()
    {
        var h = await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync(false);
        var ticket = TestData.AddTicket(h.Db, h.Customer.UserId);

        await using var first = new SqlConnection(h.Db);
        await first.OpenAsync();

        // As on Azure SQL, where a reader does not wait for a writer
        await new SqlCommand("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE", first).ExecuteNonQueryAsync();

        // The first person's change is written but not committed yet
        await using var transaction = (SqlTransaction)await first.BeginTransactionAsync();
        await new SqlCommand($"UPDATE ADefHelpDesk_Tasks SET Status = 'Active' WHERE TaskID = {ticket.TaskId}", first, transaction).ExecuteNonQueryAsync();

        var second = Task.Run(() => StaffUpdate(h, ticket, "On Hold", -1));

        // Commit when the second person's save waits for the first
        await using (var watch = new SqlConnection(h.Db))
        {
            await watch.OpenAsync();
            for (int i = 0; i < 100 && !second.IsCompleted; i++)
            {
                if ((int)(await new SqlCommand($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {first.ServerProcessId}", watch).ExecuteScalarAsync())! > 0) { break; }
                await Task.Delay(100);
            }
        }
        await transaction.CommitAsync();

        var result = await second;

        Assert.False(result.Success);
        Assert.Contains("changed by someone else", result.StatusMessage);
        Assert.Equal("Active", (await h.Ticket(ticket.TaskId)).Status);
    }

    // ---- Conversation in a given state -----------------------------------------

    private async Task<int> ChattingAsync(NextGenHarness h)
    {
        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");
        Assert.Equal(TurnStatus.Answered, start.Status);
        return start.TaskId!.Value;
    }

    private async Task<int> EscalatedAsync(NextGenHarness h)
    {
        int id = await ChattingAsync(h);
        Assert.True(await h.Conversations.EscalateAsync(await h.CustomerActor(), id, EscalateReason.CustomerAsked));
        return id;
    }

    private async Task<int> SolvedAsync(NextGenHarness h)
    {
        int id = await ChattingAsync(h);
        Assert.True(await h.Conversations.SolveAsync(await h.CustomerActor(), id));
        return id;
    }

    private async Task<int> TimedOutAsync(NextGenHarness h)
    {
        int id = await ChattingAsync(h);
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0} WHERE TaskID = {1}", DateTime.UtcNow.AddHours(-25), id));
        Assert.Equal(1, await h.Worker.CloseIdleAsync());
        return id;
    }

    // ---- Tests -------------------------------------------------------------------

    [Fact]
    public async Task Customer_gets_an_answer_and_can_solve_it()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();

        var start = await h.Conversations.StartAsync(customer, Guid.NewGuid(), "My calendar is not syncing\nIt stopped yesterday.");
        Assert.Equal(TurnStatus.Answered, start.Status);
        Assert.Contains("<strong>Settings</strong>", start.AnswerHtml);
        Assert.Equal(new[] { "Sync/Reset-sync" }, start.Sources.Select(x => x.Path));
        Assert.Equal(9, start.TurnsLeft);

        int id = start.TaskId!.Value;
        var ticket = await h.Ticket(id);
        Assert.Equal("My calendar is not syncing", ticket.Description);
        Assert.Equal("New", ticket.Status);
        Assert.Equal(0, ticket.AssignedRoleId);
        Assert.Equal(AiTicketState.Chatting, (await h.AiTicket(id)).State);

        // The ticket records how the AI searched, what it read and what it answered
        var log = await h.TableStore.ReadAiAsync(id, 20, null);
        Assert.Contains(log.Rows, x => x.Step == "kb_search" && x.Query == "sync" && x.Pages.Contains("Sync/Reset-sync"));
        Assert.Contains(log.Rows, x => x.Step == "kb_read" && x.Pages == "Sync/Reset-sync");
        Assert.Contains(log.Rows, x => x.Step == "answer" && x.Outcome == "answered");

        // Only the customer can solve it
        Assert.False(await h.Conversations.SolveAsync(await h.Actor(h.StaffUser), id));
        Assert.True(await h.Conversations.SolveAsync(customer, id));
        Assert.Equal("Resolved", (await h.Ticket(id)).Status);
        Assert.Equal(AiTicketState.Solved, (await h.AiTicket(id)).State);

        // Someone else's ticket is "not found"
        var other = TestData.AddUser(h.Db, "other");
        Assert.Null(await h.Conversations.GetAsync(await h.Actor(other), id));
        Assert.Equal(TurnStatus.NotFound, (await h.Conversations.ReplyAsync(await h.Actor(other), id, Guid.NewGuid(), "hello")).Status);
    }

    [Fact]
    public async Task Two_open_tickets_blocks_third()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        TestData.AddTicket(h.Db, requesterUserId: h.Customer.UserId, status: "Active");

        // Two tabs at once, with one ticket already open: exactly one succeeds
        var results = await Task.WhenAll(
            Task.Run(() => h.Conversations.StartAsync(customer, Guid.NewGuid(), "First question")),
            Task.Run(() => h.Conversations.StartAsync(customer, Guid.NewGuid(), "Second question")));

        Assert.Single(results, x => x.Status == TurnStatus.Answered);
        var refused = Assert.Single(results, x => x.Status == TurnStatus.TooManyOpen);
        Assert.Equal(ScreenText.TwoOpenTickets, refused.Message);

        var check = await h.Conversations.CanStartAsync(customer);
        Assert.False(check.Allowed);
        Assert.Equal(2, check.OpenTickets.Count);
    }

    [Fact]
    public async Task Message_limits()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();

        // 4,001 characters: refused, with the right text, and nothing saved
        var tooLong = await h.Conversations.StartAsync(customer, Guid.NewGuid(), new string('a', 4001));
        Assert.Equal(TurnStatus.TooLong, tooLong.Status);
        Assert.Equal("Your message is 4,001 characters. The limit is 4,000. Please shorten it.", tooLong.Message);
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskTasks.CountAsync()));
        Assert.Equal(TurnStatus.Empty, (await h.Conversations.StartAsync(customer, Guid.NewGuid(), "   ")).Status);

        // 4,000 characters: accepted, and the full text is kept; the title is shortened
        string text = string.Join(" ", Enumerable.Repeat("word", 800));
        Assert.Equal(3999, text.Length);
        text += "!";
        var start = await h.Conversations.StartAsync(customer, Guid.NewGuid(), text);
        Assert.Equal(TurnStatus.Answered, start.Status);
        int id = start.TaskId!.Value;
        Assert.True((await h.Ticket(id)).Description.Length <= 150);
        Assert.EndsWith("...", (await h.Ticket(id)).Description);
        var view = await h.Conversations.GetAsync(customer, id);
        Assert.Contains(text, System.Net.WebUtility.HtmlDecode(view!.Messages[0].Html));

        // 10 turns are answered; the 11th is refused and the state does not change
        for (int turn = 2; turn <= 10; turn++)
        {
            var reply = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "more " + turn);
            Assert.Equal(TurnStatus.Answered, reply.Status);
            Assert.Equal(10 - turn, reply.TurnsLeft);
        }

        var eleventh = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "one more");
        Assert.Equal(TurnStatus.NoTurnsLeft, eleventh.Status);
        Assert.Equal(ScreenText.NoTurnsLeft, eleventh.Message);
        Assert.Equal(AiTicketState.Chatting, (await h.AiTicket(id)).State);
        Assert.Equal(10, await CountAsync(h, id, MessageAuthor.Customer));

        view = await h.Conversations.GetAsync(customer, id);
        Assert.False(view!.CanType);

        // The daily cap
        await h.Settings.SetAsync(NextGenSettings.DailyTurnsPerCustomer, "10");
        await h.Conversations.SolveAsync(customer, id);
        var capped = await h.Conversations.StartAsync(customer, Guid.NewGuid(), "A new question");
        Assert.Equal(TurnStatus.DailyLimit, capped.Status);
        Assert.Equal(ScreenText.DailyLimit, capped.Message);
    }

    [Fact]
    public async Task Repeat_message_is_ignored()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        Guid clientId = Guid.NewGuid();

        var first = await h.Conversations.StartAsync(customer, clientId, "My calendar is not syncing");
        var again = await h.Conversations.StartAsync(customer, clientId, "My calendar is not syncing");

        Assert.Equal(TurnStatus.Answered, again.Status);
        Assert.Equal(first.TaskId, again.TaskId);
        Assert.Equal(first.AnswerHtml, again.AnswerHtml);
        Assert.Equal(1, await h.QueryAsync(c => c.AdefHelpDeskTasks.CountAsync()));
        Assert.Equal(1, await CountAsync(h, first.TaskId!.Value, MessageAuthor.Customer));
        Assert.Equal(1, (await h.AiTicket(first.TaskId.Value)).CustomerTurns);
        Assert.Equal(1, h.Ai.AnswerCalls / 3);   // search, read, answer: one answer

        // The same for a reply
        Guid replyId = Guid.NewGuid();
        await h.Conversations.ReplyAsync(customer, first.TaskId.Value, replyId, "still broken");
        await h.Conversations.ReplyAsync(customer, first.TaskId.Value, replyId, "still broken");
        Assert.Equal(2, await CountAsync(h, first.TaskId.Value, MessageAuthor.Customer));
        Assert.Equal(2, (await h.AiTicket(first.TaskId.Value)).CustomerTurns);
    }

    [Fact]
    public async Task Try_again_asks_once_more()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        Guid clientId = Guid.NewGuid();
        var answer = h.Ai.OnAnswer;

        // The first AI call fails: the message is saved and no turn is counted
        h.Ai.OnAnswer = _ => throw new InvalidOperationException("provider down");
        var failed = await h.Conversations.StartAsync(customer, clientId, "My calendar is not syncing");
        Assert.Equal(TurnStatus.AiFailed, failed.Status);
        Assert.Equal(ScreenText.AiFailed, failed.Message);
        int id = failed.TaskId!.Value;
        Assert.Equal(0, (await h.AiTicket(id)).CustomerTurns);

        // Reopening the page shows Try again on the message with no answer
        var view = await h.Conversations.GetAsync(customer, id);
        Assert.True(view!.NeedsRetry);
        Assert.Equal(clientId, view.RetryClientMessageId);

        // Try again with the same id: one message, one answer
        h.Ai.OnAnswer = answer;
        var retried = await h.Conversations.StartAsync(customer, clientId, "My calendar is not syncing");
        Assert.Equal(TurnStatus.Answered, retried.Status);
        Assert.Equal(id, retried.TaskId);
        Assert.Equal(1, await CountAsync(h, id, MessageAuthor.Customer));
        Assert.Equal(1, await CountAsync(h, id, MessageAuthor.Ai));
        Assert.Equal(1, (await h.AiTicket(id)).CustomerTurns);
        Assert.Equal(0, (await h.AiTicket(id)).FailedTurns);
    }

    [Fact]
    public async Task Two_failures_escalate()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        Guid clientId = Guid.NewGuid();
        h.Ai.OnAnswer = _ => throw new InvalidOperationException("provider down");

        Assert.Equal(TurnStatus.AiFailed, (await h.Conversations.StartAsync(customer, clientId, "Help")).Status);
        var second = await h.Conversations.StartAsync(customer, clientId, "Help");

        Assert.Equal(TurnStatus.Escalated, second.Status);
        int id = second.TaskId!.Value;
        Assert.Equal($"Thanks. Your ticket is #{id}. AI Assistant will follow up with you by email.", second.Message);

        var ai = await h.AiTicket(id);
        Assert.Equal(AiTicketState.Escalated, ai.State);
        Assert.Equal(0, ai.CustomerTurns);   // customers do not pay for our outages
        Assert.Equal(h.CatchAllRoleId, (await h.Ticket(id)).AssignedRoleId);
    }

    [Fact]
    public async Task Bad_role_uses_catch_all()
    {
        var h = await NewAsync();
        int id = await ChattingAsync(h);

        // An unknown role
        h.Ai.OnRoute = _ => FakeChatClient.Text("""{"roleId":987654,"reason":"made up","summary":"Customer cannot sync."}""");
        var bad = await h.Router.RouteAsync(id);
        Assert.Equal(h.CatchAllRoleId, bad.RoleId);
        Assert.True(bad.UsedCatchAll);

        // Not JSON at all, and an error
        h.Ai.OnRoute = _ => FakeChatClient.Text("I think billing");
        Assert.Equal(h.CatchAllRoleId, (await h.Router.RouteAsync(id)).RoleId);
        h.Ai.OnRoute = _ => throw new InvalidOperationException("down");
        Assert.Equal(h.CatchAllRoleId, (await h.Router.RouteAsync(id)).RoleId);

        // A listed role is used
        h.Ai.OnRoute = _ => FakeChatClient.Text($$"""{"roleId":{{h.BillingRoleId}},"reason":"It is about an invoice.","summary":"Customer needs a refund."}""");
        var good = await h.Router.RouteAsync(id);
        Assert.Equal(h.BillingRoleId, good.RoleId);
        Assert.False(good.UsedCatchAll);

        // Escalation: the right role, a summary for staff, and emails to both sides
        Assert.True(await h.Conversations.EscalateAsync(await h.CustomerActor(), id, EscalateReason.CustomerAsked));
        Assert.Equal(h.BillingRoleId, (await h.Ticket(id)).AssignedRoleId);
        Assert.Equal("New", (await h.Ticket(id)).Status);
        var ai = await h.AiTicket(id);
        Assert.Equal("Customer needs a refund.", ai.StaffSummary);
        Assert.Equal("It is about an invoice.", ai.RoutingReason);

        var mail = await h.QueryAsync(c => c.AdefHelpDeskOutbox.Where(x => x.TaskId == id).ToListAsync());
        Assert.Contains(mail, x => x.ToEmail == h.StaffUser.Email && x.BodyHtml.Contains("Customer needs a refund."));
        Assert.Contains(mail, x => x.ToEmail == h.Customer.Email && x.BodyHtml.Contains($"Your ticket is #{id}"));
        Assert.All(mail, x => Assert.Equal("AI Assistant", x.FromName));

        // Escalating again changes nothing and sends nothing more
        Assert.True(await h.Lifecycle.EscalateAsync(id, EscalateReason.CustomerAsked));
        Assert.Equal(mail.Count, await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.TaskId == id)));
    }

    [Fact]
    public async Task State_table_holds()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();

        async Task<(string State, string Status, int Role)> Now(int id)
        {
            var t = await h.Ticket(id);
            return ((await h.AiTicket(id)).State, t.Status, t.AssignedRoleId);
        }

        async Task FreeSlotsAsync() =>
            await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_Tasks SET RequesterUserID = -1 WHERE RequesterUserID = {0}", h.Customer.UserId));

        // ===== Row 1: the customer writes in the chat =====
        int id = await ChattingAsync(h);
        var turn = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "more");
        Assert.Equal(TurnStatus.Answered, turn.Status);                                   // Chatting: new turn
        Assert.Equal(2, (await h.AiTicket(id)).CustomerTurns);

        Assert.True(await h.Conversations.EscalateAsync(customer, id, EscalateReason.CustomerAsked));
        int outboxBefore = await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.TaskId == id));
        var added = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "one more thing");
        Assert.Equal(TurnStatus.Added, added.Status);                                     // Escalated: saved as a comment
        Assert.Equal(2, (await h.AiTicket(id)).CustomerTurns);                            //   no turn counted
        Assert.True(await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.TaskId == id)) > outboxBefore);   //   team notified
        await FreeSlotsAsync();

        foreach (var make in new Func<NextGenHarness, Task<int>>[] { SolvedAsync, TimedOutAsync })
        {
            id = await make(h);
            Assert.Equal("Resolved", (await Now(id)).Status);
            var reopened = await h.Conversations.ReplyAsync(customer, id, Guid.NewGuid(), "it came back");
            Assert.Equal(TurnStatus.Escalated, reopened.Status);                          // Solved or TimedOut: reopens
            Assert.Equal((AiTicketState.Escalated, "New", h.CatchAllRoleId), await Now(id));
            await FreeSlotsAsync();
        }

        // ===== Row 2: the customer comments on the ticket page or by password link =====
        id = await ChattingAsync(h);
        Assert.True(Comment(h, await h.Ticket(id), h.Customer, staff: false).isSuccess);
        Assert.Equal((AiTicketState.Escalated, "New", h.CatchAllRoleId), await Now(id));  // Chatting: saved and escalated
        Assert.Equal(2, await CountAsync(h, id, MessageAuthor.Customer));

        Assert.True(StaffUpdate(h, await h.Ticket(id), "Resolved", h.CatchAllRoleId).Success);
        Assert.True(Comment(h, await h.Ticket(id), null, staff: false).isSuccess);        // by password link, not signed in
        Assert.Equal((AiTicketState.Escalated, "New", h.CatchAllRoleId), await Now(id));  // Escalated, closed by staff: back to New
        await FreeSlotsAsync();

        id = await SolvedAsync(h);
        Assert.True(Comment(h, await h.Ticket(id), h.Customer, staff: false).isSuccess);
        Assert.Equal((AiTicketState.Escalated, "New", h.CatchAllRoleId), await Now(id));  // Solved: reopens
        await FreeSlotsAsync();

        // ===== Row 3: the customer clicks That solved it =====
        id = await ChattingAsync(h);
        Assert.True(await h.Conversations.SolveAsync(customer, id));
        Assert.Equal((AiTicketState.Solved, "Resolved", 0), await Now(id));               // Chatting
        Assert.True(await h.Conversations.SolveAsync(customer, id));
        Assert.Equal((AiTicketState.Solved, "Resolved", 0), await Now(id));               // Solved: no change

        id = await EscalatedAsync(h);
        await h.QueryAsync(async c =>
        {
            c.AdefHelpDeskAiDraft.Add(new AdefHelpDeskAiDraft { TaskId = id, Subject = "s", BodyMarkdown = "b", SendAs = 1, State = "Draft", CreatedByUserId = h.StaffUser.UserId, CreatedUtc = DateTime.UtcNow });
            return await c.SaveChangesAsync();
        });
        Assert.True(await h.Conversations.SolveAsync(customer, id));
        Assert.Equal((AiTicketState.Solved, "Resolved", h.CatchAllRoleId), await Now(id)); // Escalated
        Assert.Equal("Discarded", await h.QueryAsync(c => c.AdefHelpDeskAiDraft.Where(x => x.TaskId == id).Select(x => x.State).FirstAsync()));   //   unsent drafts discarded
        await FreeSlotsAsync();

        // ===== Row 4: staff change status, role or add a comment =====
        id = await ChattingAsync(h);
        int routeCallsBefore = h.Ai.RouteCalls;
        Assert.True(StaffUpdate(h, await h.Ticket(id), "Active", h.BillingRoleId).Success);
        Assert.Equal((AiTicketState.Escalated, "Active", h.BillingRoleId), await Now(id)); // Chatting: Escalated, staff values kept
        Assert.Equal(routeCallsBefore, h.Ai.RouteCalls);                                  //   the AI does not re-route

        id = await ChattingAsync(h);
        Assert.True(Comment(h, await h.Ticket(id), h.StaffUser, staff: true, type: "Comment").isSuccess);
        Assert.Equal((AiTicketState.Escalated, "New", 0), await Now(id));                 // Chatting, staff comment
        await FreeSlotsAsync();

        id = await EscalatedAsync(h);
        Assert.True(StaffUpdate(h, await h.Ticket(id), "On Hold", h.BillingRoleId).Success);
        Assert.Equal((AiTicketState.Escalated, "On Hold", h.BillingRoleId), await Now(id)); // Escalated: as today

        id = await SolvedAsync(h);
        Assert.True(StaffUpdate(h, await h.Ticket(id), "Cancelled", 0).Success);
        Assert.Equal((AiTicketState.Solved, "Cancelled", 0), await Now(id));              // Solved: status changes as today
        Assert.True(StaffUpdate(h, await h.Ticket(id), "Active", 0).Success);
        Assert.Equal((AiTicketState.Escalated, "Active", 0), await Now(id));              //   reopened: Escalated
        await FreeSlotsAsync();

        // ===== Row 5: the mode is switched off =====
        int chatting = await ChattingAsync(h);
        int escalated = await EscalatedAsync(h);
        await FreeSlotsAsync();
        int solved = await SolvedAsync(h);
        await h.Settings.SetAsync(NextGenSettings.Enabled, "False");
        Assert.Equal(1, await h.Worker.CloseIdleAsync());
        Assert.Equal(AiTicketState.Escalated, (await Now(chatting)).State);               // Chatting: escalated by the worker
        Assert.Equal(AiTicketState.Escalated, (await Now(escalated)).State);              // no change
        Assert.Equal(AiTicketState.Solved, (await Now(solved)).State);                    // no change
        await h.Settings.SetAsync(NextGenSettings.Enabled, "True");
        await FreeSlotsAsync();

        // ===== A reopen can make 3 open tickets; new questions are then blocked =====
        int old = await SolvedAsync(h);
        await ChattingAsync(h);
        await ChattingAsync(h);
        Assert.Equal(TurnStatus.Escalated, (await h.Conversations.ReplyAsync(customer, old, Guid.NewGuid(), "again")).Status);
        Assert.Equal(3, (await h.Conversations.ListMineAsync(customer, openOnly: true)).Count);
        Assert.Equal(TurnStatus.TooManyOpen, (await h.Conversations.StartAsync(customer, Guid.NewGuid(), "new question")).Status);

        // A ticket with no AI row is left alone
        var plain = TestData.AddTicket(h.Db, requesterUserId: h.Customer.UserId);
        Assert.True(Comment(h, plain, h.Customer, staff: false).isSuccess);
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskAiTicket.CountAsync(x => x.TaskId == plain.TaskId)));
    }

    [Fact]
    public async Task Stale_window_is_refused()
    {
        var h = await NewAsync();
        int id = await ChattingAsync(h);

        // A staff window opened before the escalation
        var seen = await h.Ticket(id);
        Assert.True(await h.Conversations.EscalateAsync(await h.CustomerActor(), id, EscalateReason.CustomerAsked));

        // ...then saved: refused; status and role are kept
        var result = StaffUpdate(h, seen, "Cancelled", h.BillingRoleId);
        Assert.False(result.Success);
        Assert.Contains("changed by someone else", result.StatusMessage);

        var now = await h.Ticket(id);
        Assert.Equal("New", now.Status);
        Assert.Equal(h.CatchAllRoleId, now.AssignedRoleId);

        // A fresh window saves; API callers that omit the original values behave as before
        Assert.True(StaffUpdate(h, now, "Active", h.BillingRoleId).Success);
        Assert.True(StaffUpdate(h, seen, "On Hold", h.CatchAllRoleId, sendOriginals: false).Success);
        Assert.Equal("On Hold", (await h.Ticket(id)).Status);
    }

    [Fact]
    public async Task Ai_log_survives_outage()
    {
        var h = await NewAsync();

        // Log storage is down during an answer
        h.LogStore.FailAfterWrites = 0;
        int id = await ChattingAsync(h);
        Assert.NotNull((await h.AiTicket(id)).PendingAiLogJson);
        Assert.Empty((await h.TableStore.ReadAiAsync(id, 20, null)).Rows);

        // Stored later by the worker; the buffer is emptied
        h.LogStore.FailAfterWrites = -1;
        Assert.Equal(3, await h.AiLog.FlushPendingAsync());
        Assert.Null((await h.AiTicket(id)).PendingAiLogJson);
        Assert.Equal(3, (await h.TableStore.ReadAiAsync(id, 20, null)).Rows.Count);

        // Running it again adds nothing
        Assert.Equal(0, await h.AiLog.FlushPendingAsync());
        Assert.Equal(3, (await h.TableStore.ReadAiAsync(id, 20, null)).Rows.Count);
    }

    [Fact]
    public async Task Customer_ai_never_reads_internal_pages()
    {
        var h = await NewAsync();
        await h.AddPageAsync("Internal/Refund-rules", "Refund rules", "Staff may refund up to 500 without asking. Secret code swordfish.", audience: "Internal");
        var toolResults = new List<string>();

        // The AI searches for it and asks for the internal path
        h.Ai.OnAnswer = messages =>
        {
            toolResults.Clear();
            toolResults.AddRange(messages.SelectMany(x => x.Contents).OfType<FunctionResultContent>().Select(x => x.Result?.ToString() ?? ""));
            return FakeChatClient.ToolResults(messages) switch
            {
                0 => FakeChatClient.Call("kb_search", ("query", "refund rules swordfish")),
                1 => FakeChatClient.Call("kb_read", ("path", "Internal/Refund-rules")),
                _ => FakeChatClient.Text("""{"answerMarkdown":"Refunds up to 500.","answered":true,"sourcePaths":["Internal/Refund-rules"],"suggestedNextStep":null,"isEnglish":true}"""),
            };
        };

        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "What are the refund rules?");

        // Not found, by search and by read
        Assert.Equal(2, toolResults.Count);
        Assert.Equal("[]", toolResults[0]);
        Assert.StartsWith("Not found", toolResults[1]);
        Assert.DoesNotContain(toolResults, x => x.Contains("swordfish"));
        Assert.Empty(start.Sources);

        // The store itself refuses, whatever the caller asks
        Assert.Null(await h.Kb.ReadAsync(KbReader.Customer, "Internal/Refund-rules"));
        Assert.Empty(await h.Kb.SearchAsync(KbReader.Customer, "swordfish"));
        Assert.DoesNotContain(await h.Kb.ListAsync(KbReader.Customer), x => x.Path.StartsWith("Internal"));
        Assert.NotNull(await h.Kb.ReadAsync(KbReader.Staff, "Internal/Refund-rules"));
        Assert.Single(await h.Kb.SearchAsync(KbReader.Staff, "swordfish"));

        // A page made internal disappears at once
        var page = await h.Kb.ReadAsync(KbReader.Staff, "Sync/Reset-sync");
        Assert.NotNull(await h.Kb.ReadAsync(KbReader.Customer, "Sync/Reset-sync"));
        Assert.True((await h.Kb.SaveAsync(await h.Actor(h.Admin), new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Internal", null, null, page.Markdown), page.RowVer)).Ok);
        Assert.Null(await h.Kb.ReadAsync(KbReader.Customer, "Sync/Reset-sync"));
    }

    [Fact]
    public async Task Unread_sources_are_removed()
    {
        var h = await NewAsync();

        // The AI cites a page it did not read in this answer
        h.Ai.OnAnswer = _ => FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");

        Assert.Equal(TurnStatus.Answered, start.Status);
        Assert.Empty(start.Sources);
        Assert.Contains("could not find this in our help pages", start.AnswerHtml);

        var log = await h.TableStore.ReadAiAsync(start.TaskId!.Value, 20, null);
        Assert.Contains(log.Rows, x => x.Step == "answer" && x.Outcome == "not_answered");
    }

    [Fact]
    public async Task Non_english_gets_the_notice()
    {
        var h = await NewAsync();
        h.Ai.OnAnswer = _ => FakeChatClient.Text("""{"answerMarkdown":"Bonjour","answered":false,"sourcePaths":[],"suggestedNextStep":null,"isEnglish":false}""");

        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "Mon calendrier ne se synchronise pas");

        Assert.Equal(TurnStatus.Answered, start.Status);
        Assert.Contains("Sorry, I can only help in English for now. Please write in English, or send this to the team.", start.AnswerHtml);
        Assert.DoesNotContain("Bonjour", start.AnswerHtml);

        // One turn, because it cost an AI call; Send to the team still works
        Assert.Equal(1, (await h.AiTicket(start.TaskId!.Value)).CustomerTurns);
        Assert.True(await h.Conversations.EscalateAsync(await h.CustomerActor(), start.TaskId.Value, EscalateReason.CustomerAsked));
    }

    [Fact]
    public async Task Idle_conversations()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();

        int answered = await ChattingAsync(h);

        h.Ai.OnAnswer = _ => throw new InvalidOperationException("down");
        int unanswered = (await h.Conversations.StartAsync(customer, Guid.NewGuid(), "Another question")).TaskId!.Value;

        // Nothing is idle yet
        Assert.Equal(0, await h.Worker.CloseIdleAsync());

        // 25 hours later
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0}", DateTime.UtcNow.AddHours(-25)));
        Assert.Equal(2, await h.Worker.CloseIdleAsync());

        // Answered: closed, with a visible note
        Assert.Equal(AiTicketState.TimedOut, (await h.AiTicket(answered)).State);
        Assert.Equal("Resolved", (await h.Ticket(answered)).Status);
        var view = await h.Conversations.GetAsync(customer, answered);
        Assert.Contains("Closed because we didn't hear back. Reply here if you still need help.", System.Net.WebUtility.HtmlDecode(view!.Messages[^1].Html));

        // Unanswered: escalated
        Assert.Equal(AiTicketState.Escalated, (await h.AiTicket(unanswered)).State);
        Assert.Equal(h.CatchAllRoleId, (await h.Ticket(unanswered)).AssignedRoleId);

        // A second worker finds nothing left to do
        Assert.Equal(0, await h.Worker.CloseIdleAsync());
    }

    [Fact]
    public async Task Draft_sends_once()
    {
        var h = await NewAsync();
        int id = await EscalatedAsync(h);
        var staff = await h.Actor(h.StaffUser);

        h.Ai.OnStaff = _ => FakeChatClient.Text("""
            {"reply":"Thanks, I drafted the answer.",
             "draft":{"subject":"Your calendar","bodyMarkdown":"Turn **sync** off and on again."},
             "proposal":{"kind":"NewPage","path":"Sync/Calendar","title":"Calendar sync","audience":"Customer","markdown":"# Calendar sync\nTurn sync off and on.","reason":"Asked in a ticket."}}
            """);

        var turn = await h.Staff.SendAsync(staff, id, "Tell them to turn sync off and on.", new[] { new StaffFile("notes.txt", "text/plain", "internal notes"u8.ToArray()) });
        Assert.Contains("drafted the answer", turn.ReplyHtml);
        Assert.NotNull(turn.DraftId);
        Assert.NotNull(turn.ProposalId);

        // A customer can never see the staff thread
        var customerView = await h.Conversations.GetAsync(await h.CustomerActor(), id);
        Assert.DoesNotContain(customerView!.Messages, x => x.Html.Contains("turn sync off and on", StringComparison.OrdinalIgnoreCase) || x.Html.Contains("drafted"));
        var forCustomer = AdefHelpDeskBase.Controllers.TaskController.GetTask(
            new DTOTask { taskId = id, ticketPassword = (await h.Ticket(id)).TicketPassword }, h.Customer.UserId, false, h.Db, h.Customer.Username, true);
        Assert.DoesNotContain(forCustomer.colDTOTaskDetail, x => x.detailType == DetailTypes.AiStaff);
        Assert.Throws<UnauthorizedAccessException>(() => h.Staff.GetThreadAsync(h.CustomerActor().Result, id).GetAwaiter().GetResult());

        var thread = await h.Staff.GetThreadAsync(staff, id);
        Assert.Equal(2, thread!.Messages.Count);
        var draft = thread.Draft!;

        // Nothing was sent or shown to the customer yet
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskOutbox.CountAsync(x => x.DedupeKey.StartsWith("draft-"))));

        // Two approvals at once: one comment, one outbox row
        var results = await Task.WhenAll(
            Task.Run(() => h.Staff.ApproveDraftAsync(staff, draft.DraftId, false, draft.RowVer)),
            Task.Run(() => h.Staff.ApproveDraftAsync(staff, draft.DraftId, false, draft.RowVer)));

        Assert.Single(results, x => x.Ok);
        Assert.Single(results, x => !x.Ok && x.Conflict);

        var mail = await h.QueryAsync(c => c.AdefHelpDeskOutbox.Where(x => x.DedupeKey == "draft-" + draft.DraftId).ToListAsync());
        var sent = Assert.Single(mail);
        Assert.Equal(h.Customer.Email, sent.ToEmail);
        Assert.Equal("AI Assistant", sent.FromName);
        Assert.Contains("<strong>sync</strong>", sent.BodyHtml);
        Assert.Contains("AI Assistant, AI assistant for", sent.BodyHtml);

        customerView = await h.Conversations.GetAsync(await h.CustomerActor(), id);
        Assert.Single(customerView!.Messages, x => x.Html.Contains("<strong>sync</strong>"));

        // The page proposal waits for approval too
        Assert.Null(await h.Kb.ReadAsync(KbReader.Customer, "Sync/Calendar"));
        var applied = await h.Kb.ApplyAsync(staff, turn.ProposalId!.Value, null);
        Assert.True(applied.Ok, applied.Message);
        Assert.NotNull(await h.Kb.ReadAsync(KbReader.Customer, "Sync/Calendar"));
    }

    [Fact]
    public async Task Outbox_retries_then_fails()
    {
        var h = await NewAsync();
        int id = await EscalatedAsync(h);
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("DELETE FROM ADefHelpDesk_Outbox WHERE ToEmail <> {0}", h.Customer.Email));

        int attempts = 0;
        Email.TestSinkAsync = (to, from, subject, body) => { attempts++; return Task.FromResult("SMTP is down"); };

        try
        {
            var waits = new List<double>();

            for (int round = 1; round <= 5; round++)
            {
                Assert.Equal(1, await h.Worker.SendOutboxAsync());
                var row = await h.QueryAsync(c => c.AdefHelpDeskOutbox.AsNoTracking().SingleAsync());
                Assert.Equal(round, row.Attempts);

                if (round < 5)
                {
                    Assert.Equal("Pending", row.State);
                    waits.Add(Math.Round((row.NextAttemptUtc - DateTime.UtcNow).TotalMinutes));

                    // Not due yet: nothing is sent
                    Assert.Equal(0, await h.Worker.SendOutboxAsync());
                    await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_Outbox SET NextAttemptUtc = {0}", DateTime.UtcNow.AddMinutes(-1)));
                }
                else
                {
                    Assert.Equal("Failed", row.State);
                    Assert.Equal("SMTP is down", row.LastError);
                }
            }

            Assert.Equal(new double[] { 1, 5, 30, 120 }, waits);
            Assert.Equal(5, attempts);
            Assert.Equal(0, await h.Worker.SendOutboxAsync());

            // A warning on the ticket, which the customer cannot see
            var warning = await h.QueryAsync(c => c.AdefHelpDeskTaskDetails.Where(x => x.TaskId == id && x.DetailType == "Comment").ToListAsync());
            Assert.Contains(warning, x => x.Description.Contains("could not be sent after 5 attempts"));

            // A working server: sent once
            Email.TestSinkAsync = (to, from, subject, body) => { attempts++; return Task.FromResult(""); };
            await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_Outbox SET State = 'Pending', Attempts = 0, NextAttemptUtc = {0}", DateTime.UtcNow.AddMinutes(-1)));
            var both = await Task.WhenAll(Task.Run(() => h.Worker.SendOutboxAsync()), Task.Run(() => h.Worker.SendOutboxAsync()));
            Assert.Equal(1, both.Sum());
            Assert.Equal(6, attempts);
            Assert.Equal("Sent", (await h.QueryAsync(c => c.AdefHelpDeskOutbox.AsNoTracking().SingleAsync())).State);
        }
        finally
        {
            Email.TestSinkAsync = null;
        }
    }

    [Fact]
    public async Task Old_mode_unchanged()
    {
        var h = await NewAsync(enabled: false);
        var sent = new List<string>();
        Email.TestSink = (to, subject, body) => { lock (sent) { sent.Add(to); } };

        try
        {
            // Anonymous ticket creation works as before
            var task = new DTOTask
            {
                description = "Printer is broken", requesterName = "Anna Anonymous", requesterEmail = "anna@example.test", requesterPhone = "",
                priority = "Normal", status = "New", dueDate = "", estimatedStart = "", estimatedCompletion = "", sendEmails = true,
                colDTOTaskDetail = new List<DTOTaskDetail> { new() { detailId = -1, description = "It makes a noise.", startTime = "", stopTime = "" } },
            };

            var created = Uploads(h).CreateTaskMethod(h.Db, "http://localhost/", TestPaths.ContentRoot, task, null!, "[Unauthenticated]", -1, false, false, false);
            Assert.True(created.Success, created.StatusMessage);

            var saved = await h.QueryAsync(c => c.AdefHelpDeskTasks.AsNoTracking().SingleAsync());
            Assert.Equal("Printer is broken", saved.Description);
            Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskAiTicket.CountAsync()));
            Assert.Contains("anna@example.test", sent);

            // Viewing and commenting by password link, and a staff update, work as before
            var viewed = AdefHelpDeskBase.Controllers.TaskController.GetTask(new DTOTask { taskId = saved.TaskId, ticketPassword = saved.TicketPassword }, -1, false, h.Db, "", false);
            Assert.Equal(saved.TaskId, viewed.taskId);
            Assert.True(Comment(h, saved, null, staff: false).isSuccess);
            Assert.True(StaffUpdate(h, saved, "Active", h.BillingRoleId, sendOriginals: false).Success);
            Assert.Equal("Active", (await h.Ticket(saved.TaskId)).Status);

            // The chat is not available
            Assert.Equal(TurnStatus.NotAvailable, (await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "Hello")).Status);
            Assert.False((await h.Conversations.CanStartAsync(await h.CustomerActor())).Allowed);
        }
        finally
        {
            Email.TestSink = null;
        }
    }

    [Fact]
    public async Task Answers_switched_off_only_creates_a_ticket()
    {
        var h = await NewAsync();
        await h.Settings.SetAsync(NextGenSettings.AnswerNewTickets, "False");

        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "I need an invoice");

        Assert.Equal(TurnStatus.TicketOnly, start.Status);
        Assert.Equal(0, h.Ai.AnswerCalls);
        Assert.Equal(AiTicketState.Escalated, (await h.AiTicket(start.TaskId!.Value)).State);
        Assert.Equal(h.CatchAllRoleId, (await h.Ticket(start.TaskId.Value)).AssignedRoleId);
    }
}
