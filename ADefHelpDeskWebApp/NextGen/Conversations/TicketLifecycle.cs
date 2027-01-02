#nullable enable
using ADefHelpDeskWebApp.Classes;
using AdefHelpDeskBase.Models;
using ADefHelpDeskWebApp.NextGen.Ai;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public static class AiTicketState
    {
        public const string Chatting = "Chatting";
        public const string Solved = "Solved";
        public const string TimedOut = "TimedOut";
        public const string Escalated = "Escalated";
    }

    public static class TicketStatus
    {
        public const string New = "New";
        public const string Active = "Active";
        public const string OnHold = "On Hold";
        public const string Resolved = "Resolved";
        public const string Cancelled = "Cancelled";

        /// <summary>"Open" means any status except Resolved or Cancelled.</summary>
        public static bool IsOpen(string? status) => status != Resolved && status != Cancelled;
    }

    public static class DetailTypes
    {
        public const string Visible = "Comment - Visible";
        public const string Hidden = "Comment";
        public const string Work = "Work";
        /// <summary>The staff thread with the AI, both sides. Never shown to customers.</summary>
        public const string AiStaff = "AI - Staff";
    }

    public enum EscalateReason { CustomerAsked, AiFailed, AiOff, IdleNoAnswer, ModeOff, CustomerCommented, Reopened, StaffEdited }

    /// <summary>For the static controller methods that cannot take a service. Set once at start-up.</summary>
    public static class NextGenServices
    {
        public static TicketLifecycle? Lifecycle { get; set; }
    }

    /// <summary>
    /// The only code that changes the AI state of a ticket after a comment or a status
    /// change (plan section 5.2). Tickets without an AiTicket row are left alone.
    /// Status and role are changed with conditional updates, never by overwriting.
    /// </summary>
    public sealed class TicketLifecycle
    {
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly ITicketRouter _router;
        private readonly AiRoleService _roles;
        private readonly IConfiguration _config;

        public TicketLifecycle(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, ITicketRouter router,
            AiRoleService roles, IConfiguration config)
        {
            _db = db;
            _settings = settings;
            _router = router;
            _roles = roles;
            _config = config;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        // ---- Messages ---------------------------------------------------------

        /// <summary>Adds a conversation message: an ordinary TaskDetails row plus the small side row. The caller saves.</summary>
        public static AdefHelpDeskTaskDetails AddMessage(ADefHelpDeskContext context, int taskId, int userId, MessageAuthor author,
            MessageThread thread, string html, Guid? clientMessageId = null, string? sourcesJson = null)
        {
            var detail = new AdefHelpDeskTaskDetails
            {
                TaskId = taskId,
                DetailType = thread == MessageThread.Staff ? DetailTypes.AiStaff : DetailTypes.Visible,
                InsertDate = DateTime.Now,
                UserId = userId,
                Description = html,
                ContentType = Constants.HTML,
            };

            context.AdefHelpDeskTaskDetails.Add(detail);

            // The side row needs the detail's id, so it is added by SaveMessagesAsync
            _pendingSideRows.GetOrCreateValue(context).Add((detail, author, thread, clientMessageId, sourcesJson));
            return detail;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ADefHelpDeskContext,
            List<(AdefHelpDeskTaskDetails Detail, MessageAuthor Author, MessageThread Thread, Guid? ClientMessageId, string? SourcesJson)>> _pendingSideRows = new();

        /// <summary>
        /// Saves the context, then the side rows of the messages added with AddMessage. Both saves
        /// happen in the caller's transaction, or in one of their own, so that a message is never
        /// left without the side row that says who wrote it.
        /// </summary>
        public static async Task SaveMessagesAsync(ADefHelpDeskContext context, CancellationToken ct)
        {
            await using var own = context.Database.CurrentTransaction == null ? await context.Database.BeginTransactionAsync(ct) : null;

            await context.SaveChangesAsync(ct);

            if (_pendingSideRows.TryGetValue(context, out var pending) && pending.Count > 0)
            {
                foreach (var item in pending)
                {
                    context.AdefHelpDeskAiTicketDetail.Add(new AdefHelpDeskAiTicketDetail
                    {
                        DetailId = item.Detail.DetailId,
                        Author = (byte)item.Author,
                        Thread = (byte)item.Thread,
                        ClientMessageId = item.ClientMessageId,
                        SourcesJson = item.SourcesJson,
                    });
                }

                pending.Clear();
                await context.SaveChangesAsync(ct);
            }

            if (own != null)
            {
                await own.CommitAsync(ct);
            }
        }

        // ---- Conditional updates ----------------------------------------------

        /// <summary>UPDATE ... WHERE status and role are still what was read. False means: reload and decide again.</summary>
        private static async Task<bool> TryChangeTicketAsync(ADefHelpDeskContext context, int taskId, string oldStatus, int oldRole,
            string newStatus, int newRole, CancellationToken ct)
        {
            int rows = await context.Database.ExecuteSqlRawAsync(
                "UPDATE ADefHelpDesk_Tasks SET Status = {0}, AssignedRoleID = {1} WHERE TaskID = {2} AND Status = {3} AND AssignedRoleID = {4}",
                new object[] { newStatus, newRole, taskId, oldStatus, oldRole }, ct);
            return rows == 1;
        }

        private static async Task EndScreenSessionsAsync(ADefHelpDeskContext context, int taskId, CancellationToken ct)
        {
            await context.Database.ExecuteSqlRawAsync(
                @"DELETE c FROM ADefHelpDesk_AiScreenCommand c INNER JOIN ADefHelpDesk_AiScreenSession s ON s.SessionID = c.SessionID WHERE s.TaskID = {0} AND s.EndedUtc IS NULL;
                  UPDATE ADefHelpDesk_AiScreenSession SET EndedUtc = SYSUTCDATETIME() WHERE TaskID = {0} AND EndedUtc IS NULL",
                new object[] { taskId }, ct);
        }

        // ---- Escalate ---------------------------------------------------------

        /// <summary>
        /// Sends the ticket to a team: status New, a role chosen from the descriptions
        /// (or the catch-all), state Escalated, and emails to both sides queued.
        /// StaffEdited keeps the staff member's status and role and sends nothing.
        /// Safe to call twice: an escalated ticket is left as it is.
        /// </summary>
        public async Task<bool> EscalateAsync(int taskId, EscalateReason reason, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            for (int attempt = 0; attempt < 4; attempt++)
            {
                await using var context = await _db.CreateDbContextAsync(ct);
                var ai = await context.AdefHelpDeskAiTicket.FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
                var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);

                if (ai == null || task == null)
                {
                    return false;
                }

                if (ai.State == AiTicketState.Escalated)
                {
                    return true;
                }

                if (reason == EscalateReason.StaffEdited)
                {
                    ai.State = AiTicketState.Escalated;
                    ai.BusyUntilUtc = null;
                    ai.LastActivityUtc = DateTime.UtcNow;
                    ai.RoutingReason ??= "A staff member took over this ticket.";

                    try
                    {
                        await context.SaveChangesAsync(ct);
                        await EndScreenSessionsAsync(context, taskId, ct);
                        return true;
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        continue;
                    }
                }

                // Routing asks the AI, so it happens outside any transaction
                RouteResult route = await _router.RouteAsync(taskId, ct);

                await using var transaction = await context.Database.BeginTransactionAsync(ct);

                if (!await TryChangeTicketAsync(context, taskId, task.Status, task.AssignedRoleId, TicketStatus.New, route.RoleId, ct))
                {
                    // Someone changed the ticket meanwhile: reload and decide again
                    continue;
                }

                ai.State = AiTicketState.Escalated;
                ai.BusyUntilUtc = null;
                ai.LastActivityUtc = DateTime.UtcNow;
                ai.RoutingReason = route.Reason;
                ai.StaffSummary = route.StaffSummary ?? ai.StaffSummary;

                await QueueEscalationEmailsAsync(context, task, route, options, reason, ct);

                try
                {
                    await context.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await transaction.RollbackAsync(ct);
                    continue;
                }

                await EndScreenSessionsAsync(context, taskId, ct);
                await transaction.CommitAsync(ct);

                Log.InsertLog(Connection, taskId, 0, $"{options.AiName} sent the ticket to the team ({ReasonText(reason)}). {route.Reason}");
                return true;
            }

            return false;
        }

        private static string ReasonText(EscalateReason reason) => reason switch
        {
            EscalateReason.CustomerAsked => "the customer asked for the team",
            EscalateReason.AiFailed => "the AI could not answer twice in a row",
            EscalateReason.AiOff => "AI answers are switched off",
            EscalateReason.IdleNoAnswer => "no answer was given and the conversation went idle",
            EscalateReason.ModeOff => "Next Generation App mode was switched off",
            EscalateReason.CustomerCommented => "the customer commented on the ticket",
            EscalateReason.Reopened => "the customer wrote again after it was closed",
            _ => "a staff member took over",
        };

        private async Task QueueEscalationEmailsAsync(ADefHelpDeskContext context, AdefHelpDeskTasks task, RouteResult route,
            NextGenOptions options, EscalateReason reason, CancellationToken ct)
        {
            string appName = AppName();
            string baseUrl = options.PublicBaseUrl;
            string title = WebUtility.HtmlEncode(task.Description ?? "");
            // A reopen can happen several times; each gets its own emails
            string round = reason == EscalateReason.Reopened ? "-" + DateTime.UtcNow.Ticks : "";

            // ---- The team: members of the role, or the superusers when it has none
            var team = route.RoleId > 0
                ? await (from ur in context.AdefHelpDeskUserRoles
                         join u in context.AdefHelpDeskUsers on ur.UserId equals u.UserId
                         where ur.RoleId == route.RoleId
                         select u).AsNoTracking().ToListAsync(ct)
                : new List<AdefHelpDeskUsers>();

            if (team.Count == 0)
            {
                team = await context.AdefHelpDeskUsers.AsNoTracking().Where(x => x.IsSuperUser).ToListAsync(ct);
            }

            string roleName = route.RoleId > 0
                ? (await context.AdefHelpDeskRoles.AsNoTracking().Where(x => x.Id == route.RoleId).Select(x => x.RoleName).FirstOrDefaultAsync(ct) ?? "your team")
                : "the Super Administrators";

            string ticketLink = string.IsNullOrEmpty(baseUrl) ? "" : $"<p><a href=\"{baseUrl}/tickets/{task.TaskId}\">Open ticket #{task.TaskId}</a></p>";

            foreach (var member in team.Where(x => !string.IsNullOrWhiteSpace(x.Email)))
            {
                string body =
                    $"<p>Hello {WebUtility.HtmlEncode((member.FirstName + " " + member.LastName).Trim())},</p>" +
                    $"<p>Ticket #{task.TaskId} was sent to {WebUtility.HtmlEncode(roleName)}: <b>{title}</b></p>" +
                    (string.IsNullOrWhiteSpace(route.StaffSummary) ? "" : $"<p><b>Summary:</b> {WebUtility.HtmlEncode(route.StaffSummary)}</p>") +
                    $"<p><b>Why this team:</b> {WebUtility.HtmlEncode(route.Reason)}</p>" +
                    ticketLink +
                    $"<p>{WebUtility.HtmlEncode(options.AiName)}, AI assistant for {WebUtility.HtmlEncode(appName)}</p>";

                await Outbox.AddAsync(context, task.TaskId, $"escalate-{task.TaskId}-team-{member.UserId}{round}", member.Email,
                    (member.FirstName + " " + member.LastName).Trim(), options.AiName,
                    $"A Help Desk ticket needs your team (#{task.TaskId})", body, ct);
            }

            // ---- The customer
            string? email = task.RequesterEmail;
            string name = task.RequesterName ?? "";

            if (task.RequesterUserId > 0)
            {
                var requester = await context.AdefHelpDeskUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == task.RequesterUserId, ct);
                if (requester != null)
                {
                    email = requester.Email;
                    name = (requester.FirstName + " " + requester.LastName).Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(email))
            {
                string customerLink = string.IsNullOrEmpty(baseUrl) ? "" : $"<p><a href=\"{baseUrl}/{task.TaskId}/{WebUtility.UrlEncode(task.TicketPassword)}\">View your ticket</a></p>";
                string body =
                    $"<p>Hello {WebUtility.HtmlEncode(name)},</p>" +
                    $"<p>{WebUtility.HtmlEncode(ScreenText.Escalated(task.TaskId, options.AiName))}</p>" +
                    $"<p><b>{title}</b></p>" +
                    customerLink +
                    $"<p>{WebUtility.HtmlEncode(options.AiName)}, AI assistant for {WebUtility.HtmlEncode(appName)}</p>";

                await Outbox.AddAsync(context, task.TaskId, $"escalate-{task.TaskId}-customer{round}", email!, name, options.AiName,
                    $"We received your Help Desk ticket (#{task.TaskId})", body, ct);
            }
        }

        // ---- Solve, time out --------------------------------------------------

        /// <summary>The customer says it is solved: status Resolved, state Solved, unsent drafts discarded.</summary>
        public async Task<bool> SolveAsync(int taskId, int customerUserId, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            for (int attempt = 0; attempt < 4; attempt++)
            {
                await using var context = await _db.CreateDbContextAsync(ct);
                var ai = await context.AdefHelpDeskAiTicket.FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
                var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);

                if (ai == null || task == null)
                {
                    return false;
                }

                if (ai.State == AiTicketState.Solved || ai.State == AiTicketState.TimedOut)
                {
                    return true;
                }

                await using var transaction = await context.Database.BeginTransactionAsync(ct);

                if (!await TryChangeTicketAsync(context, taskId, task.Status, task.AssignedRoleId, TicketStatus.Resolved, task.AssignedRoleId, ct))
                {
                    continue;
                }

                ai.State = AiTicketState.Solved;
                ai.BusyUntilUtc = null;
                ai.LastActivityUtc = DateTime.UtcNow;

                foreach (var draft in await context.AdefHelpDeskAiDraft.Where(x => x.TaskId == taskId && x.State == "Draft").ToListAsync(ct))
                {
                    draft.State = "Discarded";
                }

                try
                {
                    await context.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await transaction.RollbackAsync(ct);
                    continue;
                }

                await EndScreenSessionsAsync(context, taskId, ct);
                await transaction.CommitAsync(ct);

                Log.InsertLog(Connection, taskId, customerUserId, "The customer said the answer solved it. The ticket was resolved.");
                return true;
            }

            return false;
        }

        /// <summary>
        /// An idle conversation: closed with a visible note if the AI had answered,
        /// otherwise escalated. Each ticket is claimed with a conditional update, so two
        /// servers never handle the same one.
        /// </summary>
        public async Task<bool> HandleIdleAsync(int taskId, DateTime idleBeforeUtc, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);
            await using var context = await _db.CreateDbContextAsync(ct);

            // Claim: only one caller moves LastActivityUtc forward
            int claimed = await context.Database.ExecuteSqlRawAsync(
                "UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0} WHERE TaskID = {1} AND State = {2} AND LastActivityUtc < {3}",
                new object[] { DateTime.UtcNow, taskId, AiTicketState.Chatting, idleBeforeUtc }, ct);

            if (claimed != 1)
            {
                return false;
            }

            var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);

            if (!ai.HasAnswer)
            {
                return await EscalateAsync(taskId, EscalateReason.IdleNoAnswer, ct);
            }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                await using var work = await _db.CreateDbContextAsync(ct);
                var row = await work.AdefHelpDeskAiTicket.FirstOrDefaultAsync(x => x.TaskId == taskId && x.State == AiTicketState.Chatting, ct);
                var task = await work.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);

                if (row == null || task == null)
                {
                    return false;
                }

                await using var transaction = await work.Database.BeginTransactionAsync(ct);

                if (!await TryChangeTicketAsync(work, taskId, task.Status, task.AssignedRoleId, TicketStatus.Resolved, task.AssignedRoleId, ct))
                {
                    continue;
                }

                row.State = AiTicketState.TimedOut;
                row.BusyUntilUtc = null;
                AddMessage(work, taskId, 0, MessageAuthor.Ai, MessageThread.Customer, MarkdownRenderer.TextToHtml(ScreenText.IdleClose));

                try
                {
                    await SaveMessagesAsync(work, ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await transaction.RollbackAsync(ct);
                    continue;
                }

                await EndScreenSessionsAsync(work, taskId, ct);
                await transaction.CommitAsync(ct);

                Log.InsertLog(Connection, taskId, 0, $"{options.AiName} closed the conversation because the customer did not reply.");
                return true;
            }

            return false;
        }

        // ---- Called from the existing comment and update code ------------------

        /// <summary>
        /// After a comment was saved by the ticket page, a password link or the external API.
        /// </summary>
        public async Task OnCommentSavedAsync(int taskId, int detailId, string? detailType, int commenterUserId, bool commenterIsStaff, CancellationToken ct = default)
        {
            string state;
            string status;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
                if (ai == null)
                {
                    return;
                }

                state = ai.State;
                status = await context.AdefHelpDeskTasks.AsNoTracking().Where(x => x.TaskId == taskId).Select(x => x.Status).FirstAsync(ct);

                // A visible comment belongs to the conversation the customer sees
                if (detailType == DetailTypes.Visible && !await context.AdefHelpDeskAiTicketDetail.AnyAsync(x => x.DetailId == detailId, ct))
                {
                    context.AdefHelpDeskAiTicketDetail.Add(new AdefHelpDeskAiTicketDetail
                    {
                        DetailId = detailId,
                        Author = (byte)(commenterIsStaff ? MessageAuthor.Staff : MessageAuthor.Customer),
                        Thread = (byte)MessageThread.Customer,
                    });
                    await context.SaveChangesAsync(ct);
                }

                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0} WHERE TaskID = {1}", new object[] { DateTime.UtcNow, taskId }, ct);
            }

            if (commenterIsStaff)
            {
                // Staff add a comment: Chatting becomes Escalated, keeping the staff member's values
                if (state == AiTicketState.Chatting)
                {
                    await EscalateAsync(taskId, EscalateReason.StaffEdited, ct);
                }

                return;
            }

            switch (state)
            {
                case AiTicketState.Chatting:
                    await EscalateAsync(taskId, EscalateReason.CustomerCommented, ct);
                    break;

                case AiTicketState.Escalated:
                    // If staff had set Resolved or Cancelled, the customer's comment reopens the ticket
                    if (!TicketStatus.IsOpen(status))
                    {
                        await using var context = await _db.CreateDbContextAsync(ct);
                        await context.Database.ExecuteSqlRawAsync(
                            "UPDATE ADefHelpDesk_Tasks SET Status = {0} WHERE TaskID = {1} AND Status = {2}",
                            new object[] { TicketStatus.New, taskId, status }, ct);
                    }
                    break;

                default:
                    await ReopenAsync(taskId, ct);
                    break;
            }
        }

        /// <summary>A customer writes on a solved or timed-out ticket: Escalated, status New, routed.</summary>
        public async Task ReopenAsync(int taskId, CancellationToken ct = default)
        {
            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                // Back to Chatting first, so that EscalateAsync does its normal work
                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_AiTicket SET State = {0} WHERE TaskID = {1} AND State IN ({2}, {3})",
                    new object[] { AiTicketState.Chatting, taskId, AiTicketState.Solved, AiTicketState.TimedOut }, ct);
            }

            await EscalateAsync(taskId, EscalateReason.Reopened, ct);
        }

        /// <summary>After staff saved the ticket (status, role or other fields).</summary>
        public async Task OnTicketUpdatedAsync(int taskId, CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);

            if (ai == null)
            {
                return;
            }

            string status = await context.AdefHelpDeskTasks.AsNoTracking().Where(x => x.TaskId == taskId).Select(x => x.Status).FirstAsync(ct);

            // Chatting: staff took over. Solved or timed out: staff reopened it.
            if (ai.State == AiTicketState.Chatting
                || ((ai.State == AiTicketState.Solved || ai.State == AiTicketState.TimedOut) && TicketStatus.IsOpen(status)))
            {
                if (ai.State != AiTicketState.Chatting)
                {
                    await context.Database.ExecuteSqlRawAsync(
                        "UPDATE ADefHelpDesk_AiTicket SET State = {0} WHERE TaskID = {1}", new object[] { AiTicketState.Chatting, taskId }, ct);
                }

                await EscalateAsync(taskId, EscalateReason.StaffEdited, ct);
            }
        }

        /// <summary>The synchronous callers (the existing static controller methods) use these.</summary>
        public void OnCommentSaved(int taskId, int detailId, string? detailType, int commenterUserId, bool commenterIsStaff)
        {
            try
            {
                Task.Run(() => OnCommentSavedAsync(taskId, detailId, detailType, commenterUserId, commenterIsStaff)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.InsertSystemLog(Connection, Constants.TaskUpdateError, "", $"The AI state of Task # {taskId} could not be updated after a comment: {ex.GetBaseException().Message}");
            }
        }

        public void OnTicketUpdated(int taskId)
        {
            try
            {
                Task.Run(() => OnTicketUpdatedAsync(taskId)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.InsertSystemLog(Connection, Constants.TaskUpdateError, "", $"The AI state of Task # {taskId} could not be updated after an edit: {ex.GetBaseException().Message}");
            }
        }

        private string AppName()
        {
            try
            {
                string name = new GeneralSettings(Connection).ApplicationName;
                return string.IsNullOrWhiteSpace(name) ? "the help desk" : name;
            }
            catch (Exception)
            {
                return "the help desk";
            }
        }
    }

    /// <summary>The fixed texts customers see (plan section 6.11).</summary>
    public static class ScreenText
    {
        public const string ChatTitle = "How can we help you today?";
        public const string NotSignedIn = "Please sign in to ask a question.";
        public static string TooLong(int length) => $"Your message is {length:N0} characters. The limit is 4,000. Please shorten it.";
        public const string TwoOpenTickets = "You already have 2 open tickets, which is the limit. You can add to one of them below.";
        public const string NoTurnsLeft = "We've reached 10 replies in this conversation. Did that solve it, or should we send it to the team?";
        public const string DailyLimit = "You've reached today's limit for questions. Please try again tomorrow.";
        public static string Escalated(int taskId, string aiName) => $"Thanks. Your ticket is #{taskId}. {aiName} will follow up with you by email.";
        public const string AiFailed = "I couldn't answer just now. Your message is saved. Try again, or send it to the team.";
        public const string IdleClose = "Closed because we didn't hear back. Reply here if you still need help.";
        public const string NotEnglish = "Sorry, I can only help in English for now. Please write in English, or send this to the team.";
        public static string SiteNotReady(string site) => $"I couldn't connect to {site}. I'll explain the steps here instead.";
        public const string ConsentTextVersion = "2027-01-01";   // the date the text below last changed: it is stored with every approval
        public static string Consent(string aiName, string site) =>
            $"{aiName} would like to help you on {site}: highlight things, move between pages and fill in fields. It sees the page's headings and the names of its buttons and fields, not what you typed. It can't see your passwords, other websites or other programs. You can stop it at any time. We record this approval with your IP address.";
        public static string HelpConnected(string aiName) => $"{aiName} can now help you on the page you came from. You can stop it here or there.";
        public const string HelpEnded = "The help on the page has ended.";
        public const string Busy = "I'm still working on your last message. Please wait a moment.";
        public const string NotAvailable = "Asking questions here is not available right now.";
        public const string Empty = "Please type your question.";
    }
}
