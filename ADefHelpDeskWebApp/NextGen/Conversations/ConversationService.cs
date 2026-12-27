#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public enum TurnStatus { Answered, Escalated, TicketOnly, TooManyOpen, TooLong, Empty, NoTurnsLeft, DailyLimit, Busy, AiFailed, NotFound, NotAvailable, Added }

    public sealed record OpenTicket(int TaskId, string Title, string Status, string? AiState);
    public sealed record StartCheck(bool Allowed, string? Message, IReadOnlyList<OpenTicket> OpenTickets);
    public sealed record TurnResult(TurnStatus Status, int? TaskId, string? AnswerHtml,
        IReadOnlyList<KbSource> Sources, int TurnsLeft, string? Message)
    {
        public static TurnResult Of(TurnStatus status, string? message, int? taskId = null, int turnsLeft = 0) =>
            new(status, taskId, null, Array.Empty<KbSource>(), turnsLeft, message);
    }

    public sealed record ConversationMessage(int DetailId, MessageAuthor Author, string AuthorName, string Html, DateTime Created,
        IReadOnlyList<KbSource> Sources, Guid? ClientMessageId);

    public sealed record ConversationView(int TaskId, string Title, string State, string Status, string AiName, string? AssignedRoleName,
        IReadOnlyList<ConversationMessage> Messages, int TurnsLeft, bool CanType, bool NeedsRetry, Guid? RetryClientMessageId, string? Notice);

    public interface IConversationService
    {
        Task<StartCheck> CanStartAsync(HelpDeskActor actor, CancellationToken ct = default);
        Task<TurnResult> StartAsync(HelpDeskActor actor, Guid clientMessageId, string text, CancellationToken ct = default);
        Task<TurnResult> ReplyAsync(HelpDeskActor actor, int taskId, Guid clientMessageId, string text, CancellationToken ct = default);
        Task<ConversationView?> GetAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default);
        Task<bool> SolveAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default);
        Task<bool> EscalateAsync(HelpDeskActor actor, int taskId, EscalateReason reason, CancellationToken ct = default);
        /// <summary>The actor's tickets, newest first, for "my tickets".</summary>
        Task<IReadOnlyList<OpenTicket>> ListMineAsync(HelpDeskActor actor, bool openOnly, CancellationToken ct = default);
    }

    /// <summary>
    /// Starts tickets, enforces the limits, saves turns, solves and escalates. Every
    /// conversation is a normal ticket: its messages are ordinary TaskDetails rows.
    /// </summary>
    public sealed class ConversationService : IConversationService
    {
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly ISupportAgent _agent;
        private readonly TicketLifecycle _lifecycle;
        private readonly IKnowledgeStore _kb;
        private readonly IConfiguration _config;

        public ConversationService(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, ISupportAgent agent,
            TicketLifecycle lifecycle, IKnowledgeStore kb, IConfiguration config)
        {
            _db = db;
            _settings = settings;
            _agent = agent;
            _lifecycle = lifecycle;
            _kb = kb;
            _config = config;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        // ---- Checks -----------------------------------------------------------

        /// <summary>Every open ticket of the customer counts, whichever mode created it.</summary>
        private static async Task<List<OpenTicket>> OpenTicketsAsync(ADefHelpDeskContext context, int userId, CancellationToken ct)
        {
            return await (from task in context.AdefHelpDeskTasks.AsNoTracking()
                          where task.RequesterUserId == userId
                          where task.Status != TicketStatus.Resolved && task.Status != TicketStatus.Cancelled
                          orderby task.TaskId descending
                          select new OpenTicket(task.TaskId, task.Description, task.Status,
                              context.AdefHelpDeskAiTicket.Where(a => a.TaskId == task.TaskId).Select(a => a.State).FirstOrDefault()))
                .ToListAsync(ct);
        }

        private static async Task<int> TurnsTodayAsync(ADefHelpDeskContext context, int userId, CancellationToken ct)
        {
            DateTime today = DateTime.UtcNow.Date;
            return await context.AdefHelpDeskAiUsage.AsNoTracking()
                .Where(x => x.UserId == userId && x.UsageDate == today).Select(x => x.Turns).FirstOrDefaultAsync(ct);
        }

        public async Task<StartCheck> CanStartAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            if (!options.Enabled || actor.UserId < 1)
            {
                return new StartCheck(false, ScreenText.NotAvailable, Array.Empty<OpenTicket>());
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            var open = await OpenTicketsAsync(context, actor.UserId, ct);

            if (open.Count >= NextGenLimits.MaxOpenTickets)
            {
                return new StartCheck(false, ScreenText.TwoOpenTickets, open);
            }

            if (options.AnswerNewTickets && await TurnsTodayAsync(context, actor.UserId, ct) >= options.DailyTurnsPerCustomer)
            {
                return new StartCheck(false, ScreenText.DailyLimit, open);
            }

            return new StartCheck(true, null, open);
        }

        public async Task<IReadOnlyList<OpenTicket>> ListMineAsync(HelpDeskActor actor, bool openOnly, CancellationToken ct = default)
        {
            if (actor.UserId < 1)
            {
                return Array.Empty<OpenTicket>();
            }

            await using var context = await _db.CreateDbContextAsync(ct);

            if (openOnly)
            {
                return await OpenTicketsAsync(context, actor.UserId, ct);
            }

            return await (from task in context.AdefHelpDeskTasks.AsNoTracking()
                          where task.RequesterUserId == actor.UserId
                          orderby task.TaskId descending
                          select new OpenTicket(task.TaskId, task.Description, task.Status,
                              context.AdefHelpDeskAiTicket.Where(a => a.TaskId == task.TaskId).Select(a => a.State).FirstOrDefault()))
                .Take(200).ToListAsync(ct);
        }

        private static TurnResult? CheckText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return TurnResult.Of(TurnStatus.Empty, ScreenText.Empty);
            }

            // The customer's words are never cut short to fit: a long message is refused and nothing is saved
            if (text.Length > NextGenLimits.MaxMessageChars)
            {
                return TurnResult.Of(TurnStatus.TooLong, ScreenText.TooLong(text.Length));
            }

            return null;
        }

        /// <summary>First line, cut at a word to at most 147 characters plus "...". The full text goes in the first message.</summary>
        public static string MakeTitle(string text)
        {
            string line = (text ?? "").Trim().Split('\n', '\r')[0].Trim();

            if (line.Length == 0)
            {
                line = "Question";
            }

            if (line.Length <= 150)
            {
                return line;
            }

            string cut = line.Substring(0, 147);
            int space = cut.LastIndexOf(' ');
            if (space > 60)
            {
                cut = cut.Substring(0, space);
            }

            return cut.TrimEnd() + "...";
        }

        // ---- Start ------------------------------------------------------------

        public async Task<TurnResult> StartAsync(HelpDeskActor actor, Guid clientMessageId, string text, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            if (!options.Enabled || actor.UserId < 1)
            {
                return TurnResult.Of(TurnStatus.NotAvailable, ScreenText.NotAvailable);
            }

            if (CheckText(text) is { } bad)
            {
                return bad;
            }

            // A double click or Try again: the message is already saved
            if (await RepeatAsync(actor, clientMessageId, ct) is { } repeat)
            {
                return repeat;
            }

            int taskId;
            int detailId;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                // A new question at the daily limit: there is no ticket to escalate, so just say so
                if (options.AnswerNewTickets && await TurnsTodayAsync(context, actor.UserId, ct) >= options.DailyTurnsPerCustomer)
                {
                    return TurnResult.Of(TurnStatus.DailyLimit, ScreenText.DailyLimit);
                }

                await using var transaction = await context.Database.BeginTransactionAsync(ct);

                // The count and the insert happen under one lock, so two tabs cannot both pass
                await context.Database.ExecuteSqlRawAsync(
                    "EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000",
                    new object[] { "ADefHelpDesk-NewTicket-" + actor.UserId }, ct);

                var open = await OpenTicketsAsync(context, actor.UserId, ct);
                if (open.Count >= NextGenLimits.MaxOpenTickets)
                {
                    return new TurnResult(TurnStatus.TooManyOpen, null, null, Array.Empty<KbSource>(), 0, ScreenText.TwoOpenTickets);
                }

                var task = new AdefHelpDeskTasks
                {
                    PortalId = -1,
                    Description = MakeTitle(text),
                    Status = TicketStatus.New,
                    Priority = "Normal",
                    CreatedDate = DateTime.Now,
                    AssignedRoleId = 0,
                    TicketPassword = Utility.CreateRandomKey(10),
                    RequesterUserId = actor.UserId,
                    RequesterName = actor.DisplayName,
                    RequesterEmail = actor.Email,
                    RequesterPhone = "",
                };

                context.AdefHelpDeskTasks.Add(task);
                await context.SaveChangesAsync(ct);

                context.AdefHelpDeskAiTicket.Add(new AdefHelpDeskAiTicket
                {
                    TaskId = task.TaskId,
                    State = AiTicketState.Chatting,
                    LastActivityUtc = DateTime.UtcNow,
                });

                var detail = TicketLifecycle.AddMessage(context, task.TaskId, actor.UserId, MessageAuthor.Customer, MessageThread.Customer,
                    MarkdownRenderer.TextToHtml(text), clientMessageId);

                try
                {
                    await TicketLifecycle.SaveMessagesAsync(context, ct);
                    await transaction.CommitAsync(ct);
                }
                catch (DbUpdateException)
                {
                    // The same client message id arrived twice at the same moment
                    await transaction.RollbackAsync(ct);
                    return await RepeatAsync(actor, clientMessageId, ct) ?? TurnResult.Of(TurnStatus.Busy, ScreenText.Busy);
                }

                taskId = task.TaskId;
                detailId = detail.DetailId;
            }

            Log.InsertLog(Connection, taskId, actor.UserId, $"{actor.UserName} created ticket.");

            if (!options.AnswerNewTickets || !options.Ai.IsComplete)
            {
                // AI answers switched off: the box only creates a ticket and escalates it
                await _lifecycle.EscalateAsync(taskId, EscalateReason.AiOff, ct);
                return TurnResult.Of(TurnStatus.TicketOnly, ScreenText.Escalated(taskId, options.AiName), taskId);
            }

            return await AnswerTurnAsync(actor, taskId, ct);
        }

        // ---- Reply ------------------------------------------------------------

        public async Task<TurnResult> ReplyAsync(HelpDeskActor actor, int taskId, Guid clientMessageId, string text, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            if (CheckText(text) is { } bad)
            {
                return bad with { TaskId = taskId };
            }

            if (await RepeatAsync(actor, clientMessageId, ct) is { } repeat)
            {
                return repeat;
            }

            string state;
            DateTime? claim = null;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var owned = await OwnedAsync(context, actor, taskId, ct);
                if (owned == null)
                {
                    return TurnResult.Of(TurnStatus.NotFound, "Ticket not found.");
                }

                if (owned.Value.Ai.State == AiTicketState.Chatting)
                {
                    if (!options.Enabled)
                    {
                        return TurnResult.Of(TurnStatus.NotAvailable, ScreenText.NotAvailable, taskId);
                    }

                    // The turn is claimed before the message is saved. A message that was saved while
                    // another one was being answered would look answered, and never get its own answer.
                    claim = await ClaimTurnAsync(context, taskId, ct);
                }
            }

            try
            {
                await using var context = await _db.CreateDbContextAsync(ct);
                var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);
                state = ai.State;

                if (state == AiTicketState.Chatting)
                {
                    if (claim == null)
                    {
                        // Another message is being answered. This one is not saved: the customer sends it again.
                        return TurnResult.Of(TurnStatus.Busy, ScreenText.Busy, taskId, Math.Max(0, NextGenLimits.MaxTurns - ai.CustomerTurns));
                    }

                    // Reaching 10 turns does not change the state: the customer chooses Solved or Send to the team
                    if (ai.CustomerTurns >= NextGenLimits.MaxTurns)
                    {
                        await ReleaseTurnAsync(taskId, claim.Value);
                        return TurnResult.Of(TurnStatus.NoTurnsLeft, ScreenText.NoTurnsLeft, taskId);
                    }

                    if (await TurnsTodayAsync(context, actor.UserId, ct) >= options.DailyTurnsPerCustomer)
                    {
                        await ReleaseTurnAsync(taskId, claim.Value);
                        return TurnResult.Of(TurnStatus.DailyLimit, ScreenText.DailyLimit, taskId, NextGenLimits.MaxTurns - ai.CustomerTurns);
                    }
                }

                await using var transaction = await context.Database.BeginTransactionAsync(ct);
                await LockTicketAsync(context, taskId, ct);

                // Solve, escalate and time-out wait for these rows, so the message is saved in the state that was read
                int unchanged = await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_AiTicket SET LastActivityUtc = {0} WHERE TaskID = {1} AND State = {2}",
                    new object[] { DateTime.UtcNow, taskId, state }, ct);

                if (unchanged != 1)
                {
                    // The state changed in this very moment. Nothing was saved; sending again follows the new state.
                    return TurnResult.Of(TurnStatus.Busy, ScreenText.Busy, taskId);
                }

                // Save before asking the AI: a dropped connection loses nothing
                TicketLifecycle.AddMessage(context, taskId, actor.UserId, MessageAuthor.Customer, MessageThread.Customer,
                    MarkdownRenderer.TextToHtml(text), clientMessageId);

                await TicketLifecycle.SaveMessagesAsync(context, ct);
                await transaction.CommitAsync(ct);
            }
            catch (Exception ex)
            {
                if (claim != null)
                {
                    await ReleaseTurnAsync(taskId, claim.Value);
                }

                if (ex is DbUpdateException)
                {
                    // The same client message id arrived twice at the same moment
                    return await RepeatAsync(actor, clientMessageId, ct) ?? TurnResult.Of(TurnStatus.Busy, ScreenText.Busy, taskId);
                }

                throw;
            }

            Log.InsertLog(Connection, taskId, actor.UserId, $"{actor.UserName} inserted ticket detail.");

            switch (state)
            {
                case AiTicketState.Chatting:
                    return await AnswerTurnAsync(actor, taskId, ct, claim);

                case AiTicketState.Escalated:
                    // Saved as a comment; the team is notified; no turn is counted
                    await NotifyTeamOfCommentAsync(taskId, options, ct);
                    return TurnResult.Of(TurnStatus.Added, "Your message was added to the ticket. The team has been told.", taskId);

                default:
                    // Solved or timed out: replying reopens it, even at the two-ticket limit
                    await _lifecycle.ReopenAsync(taskId, ct);
                    return TurnResult.Of(TurnStatus.Escalated, ScreenText.Escalated(taskId, options.AiName), taskId);
            }
        }

        /// <summary>A customer's comment on an escalated ticket: status back to New if staff had closed it, and an email to the team.</summary>
        private async Task NotifyTeamOfCommentAsync(int taskId, NextGenOptions options, CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);

            if (!TicketStatus.IsOpen(task.Status))
            {
                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_Tasks SET Status = {0} WHERE TaskID = {1} AND Status = {2}",
                    new object[] { TicketStatus.New, taskId, task.Status }, ct);
            }

            var team = task.AssignedRoleId > 0
                ? await (from ur in context.AdefHelpDeskUserRoles
                         join u in context.AdefHelpDeskUsers on ur.UserId equals u.UserId
                         where ur.RoleId == task.AssignedRoleId
                         select u).AsNoTracking().ToListAsync(ct)
                : new List<AdefHelpDeskUsers>();

            if (team.Count == 0)
            {
                team = await context.AdefHelpDeskUsers.AsNoTracking().Where(x => x.IsSuperUser).ToListAsync(ct);
            }

            string link = string.IsNullOrEmpty(options.PublicBaseUrl) ? "" : $"<p><a href=\"{options.PublicBaseUrl}/tickets/{taskId}\">Open ticket #{taskId}</a></p>";
            string key = DateTime.UtcNow.Ticks.ToString();

            foreach (var member in team.Where(x => !string.IsNullOrWhiteSpace(x.Email)))
            {
                await Outbox.AddAsync(context, taskId, $"comment-{taskId}-{member.UserId}-{key}", member.Email,
                    (member.FirstName + " " + member.LastName).Trim(), options.AiName,
                    $"A Help Desk ticket assigned to your Role has been updated (#{taskId})",
                    $"<p>The customer added a message to ticket #{taskId}: <b>{System.Net.WebUtility.HtmlEncode(task.Description)}</b></p>{link}", ct);
            }

            await context.SaveChangesAsync(ct);
        }

        // ---- Repeat and answer -------------------------------------------------

        /// <summary>
        /// A repeated client message id: returns the saved answer. If there is none, the
        /// AI is asked again without saving the message twice. Null when the id is new.
        /// </summary>
        private async Task<TurnResult?> RepeatAsync(HelpDeskActor actor, Guid clientMessageId, CancellationToken ct)
        {
            if (clientMessageId == Guid.Empty)
            {
                return null;
            }

            int taskId;
            string state;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var found = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                                   join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                                   join task in context.AdefHelpDeskTasks.AsNoTracking() on detail.TaskId equals task.TaskId
                                   where side.ClientMessageId == clientMessageId
                                   select new { detail.DetailId, task.TaskId, task.RequesterUserId }).FirstOrDefaultAsync(ct);

                if (found == null)
                {
                    return null;
                }

                if (actor.UserId < 1 || found.RequesterUserId != actor.UserId)
                {
                    return TurnResult.Of(TurnStatus.NotFound, "Ticket not found.");
                }

                taskId = found.TaskId;
                var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);
                state = ai.State;

                // Is there an AI answer after this message?
                var answer = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                                    join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                                    where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Customer
                                    where side.Author == (byte)MessageAuthor.Ai && detail.DetailId > found.DetailId
                                    orderby detail.DetailId
                                    select new { detail.Description, side.SourcesJson }).FirstOrDefaultAsync(ct);

                if (answer != null)
                {
                    return new TurnResult(TurnStatus.Answered, taskId, answer.Description, ReadSources(answer.SourcesJson),
                        Math.Max(0, NextGenLimits.MaxTurns - ai.CustomerTurns), null);
                }
            }

            var options = await _settings.GetAsync(ct);

            if (state != AiTicketState.Chatting)
            {
                return Ended(taskId, state, options);
            }

            return await AnswerTurnAsync(actor, taskId, ct);
        }

        // ---- The claim on a turn ------------------------------------------------

        /// <summary>
        /// One answer at a time: the claim is one conditional update and expires after 120 seconds.
        /// The returned time is what BusyUntilUtc holds while the claim is ours; null means the
        /// conversation is busy, or no longer with the AI.
        /// </summary>
        private static async Task<DateTime?> ClaimTurnAsync(ADefHelpDeskContext context, int taskId, CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            DateTime until = now.AddSeconds(120);

            int claimed = await context.Database.ExecuteSqlRawAsync(
                "UPDATE ADefHelpDesk_AiTicket SET BusyUntilUtc = {0} WHERE TaskID = {1} AND State = {2} AND (BusyUntilUtc IS NULL OR BusyUntilUtc < {3})",
                new object[] { until, taskId, AiTicketState.Chatting, now }, ct);

            return claimed == 1 ? until : null;
        }

        /// <summary>
        /// Locks the ticket until the transaction ends. Solve, escalate and time-out change the ticket
        /// first and the conversation second; locking in the same order avoids a deadlock with them.
        /// </summary>
        private static Task LockTicketAsync(ADefHelpDeskContext context, int taskId, CancellationToken ct) =>
            context.Database.ExecuteSqlRawAsync(
                "DECLARE @id int; SELECT @id = TaskID FROM ADefHelpDesk_Tasks WITH (UPDLOCK, HOLDLOCK) WHERE TaskID = {0}", new object[] { taskId }, ct);

        /// <summary>Gives a claim back. A claim that is no longer ours is left alone.</summary>
        private async Task ReleaseTurnAsync(int taskId, DateTime claim)
        {
            await using var context = await _db.CreateDbContextAsync(CancellationToken.None);
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE ADefHelpDesk_AiTicket SET BusyUntilUtc = NULL WHERE TaskID = {0} AND BusyUntilUtc = {1}",
                new object[] { taskId, claim }, CancellationToken.None);
        }

        /// <summary>The conversation is no longer with the AI. The page shows the notice of the new state.</summary>
        private static TurnResult Ended(int taskId, string state, NextGenOptions options) => TurnResult.Of(TurnStatus.Escalated, state switch
        {
            AiTicketState.Solved => "You marked this as solved. Reply here if you still need help.",
            AiTicketState.TimedOut => ScreenText.IdleClose,
            _ => ScreenText.Escalated(taskId, options.AiName),
        }, taskId);

        /// <summary>
        /// Asks the AI for one answer to the conversation as it is saved now. claim is the turn the
        /// caller already claimed. The answer is saved only while that claim still holds: when the
        /// conversation was solved, escalated or closed meanwhile, the answer is thrown away.
        /// </summary>
        private async Task<TurnResult> AnswerTurnAsync(HelpDeskActor actor, int taskId, CancellationToken ct, DateTime? claim = null)
        {
            var options = await _settings.GetAsync(ct);
            List<ChatTurn> turns;
            string? screenOrigin;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                claim ??= await ClaimTurnAsync(context, taskId, ct);

                if (claim == null)
                {
                    return TurnResult.Of(TurnStatus.Busy, ScreenText.Busy, taskId);
                }

                DateTime now = DateTime.UtcNow;
                turns = await TurnsAsync(context, taskId, ct);
                screenOrigin = await context.AdefHelpDeskAiScreenSession.AsNoTracking()
                    .Where(x => x.TaskId == taskId && x.EndedUtc == null && x.UntilUtc > now)
                    .Select(x => x.SiteOrigin).FirstOrDefaultAsync(ct);
            }

            AgentReply? reply = null;

            try
            {
                reply = await _agent.AnswerAsync(new AgentRequest(actor, taskId, turns, screenOrigin), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Handled below: failed calls do not count as turns
            }

            // A message that is not in English gets the fixed reply. It counts as a turn, because it cost an AI call.
            string html = "";
            var sources = new List<KbSource>();

            if (reply is { IsEnglish: false })
            {
                html = MarkdownRenderer.TextToHtml(ScreenText.NotEnglish);
            }
            else if (reply != null)
            {
                html = MarkdownRenderer.ToHtml(reply.AnswerMarkdown);

                foreach (string path in reply.SourcePaths)
                {
                    var page = await _kb.ReadAsync(KbReader.Customer, path, ct);
                    if (page != null)
                    {
                        sources.Add(new KbSource(page.Path, page.Title));
                    }
                }
            }

            for (int attempt = 0; ; attempt++)
            {
                await using var context = await _db.CreateDbContextAsync(ct);
                await using var transaction = await context.Database.BeginTransactionAsync(ct);
                await LockTicketAsync(context, taskId, ct);
                var ai = await context.AdefHelpDeskAiTicket.FirstOrDefaultAsync(x => x.TaskId == taskId, ct);

                if (ai == null)
                {
                    return TurnResult.Of(TurnStatus.NotFound, "Ticket not found.");
                }

                if (ai.State != AiTicketState.Chatting)
                {
                    // Solved, escalated or closed while the AI was thinking: nothing is saved or counted
                    return Ended(taskId, ai.State, options);
                }

                if (ai.BusyUntilUtc != claim)
                {
                    // The claim ran out and another request has the turn
                    return TurnResult.Of(TurnStatus.Busy, ScreenText.Busy, taskId);
                }

                if (reply == null)
                {
                    ai.FailedTurns++;
                    ai.BusyUntilUtc = null;
                    bool second = ai.FailedTurns >= 2;

                    try
                    {
                        await context.SaveChangesAsync(ct);
                        await transaction.CommitAsync(ct);
                    }
                    catch (DbUpdateConcurrencyException) when (attempt < 5)
                    {
                        // The row changed since it was read: read it again and decide again
                        continue;
                    }

                    if (second)
                    {
                        // Two failures in a row escalate. Customers should not pay for our outages.
                        await _lifecycle.EscalateAsync(taskId, EscalateReason.AiFailed, ct);
                        return TurnResult.Of(TurnStatus.Escalated, ScreenText.Escalated(taskId, options.AiName), taskId);
                    }

                    return TurnResult.Of(TurnStatus.AiFailed, ScreenText.AiFailed, taskId, Math.Max(0, NextGenLimits.MaxTurns - ai.CustomerTurns));
                }

                TicketLifecycle.AddMessage(context, taskId, 0, MessageAuthor.Ai, MessageThread.Customer, html, null,
                    sources.Count > 0 ? JsonSerializer.Serialize(sources) : null);

                ai.CustomerTurns++;
                ai.FailedTurns = 0;
                ai.HasAnswer = true;
                ai.BusyUntilUtc = null;
                ai.LastActivityUtc = DateTime.UtcNow;

                try
                {
                    await TicketLifecycle.SaveMessagesAsync(context, ct);
                    await transaction.CommitAsync(ct);
                }
                catch (DbUpdateConcurrencyException) when (attempt < 5)
                {
                    continue;
                }

                // Count the turn against the customer's day (UTC)
                await context.Database.ExecuteSqlRawAsync(@"
UPDATE ADefHelpDesk_AiUsage SET Turns = Turns + 1 WHERE UserID = {0} AND UsageDate = {1}
IF @@ROWCOUNT = 0
BEGIN TRY
    INSERT INTO ADefHelpDesk_AiUsage (UserID, UsageDate, Turns) VALUES ({0}, {1}, 1)
END TRY
BEGIN CATCH
    UPDATE ADefHelpDesk_AiUsage SET Turns = Turns + 1 WHERE UserID = {0} AND UsageDate = {1}
END CATCH", new object[] { actor.UserId, DateTime.UtcNow.Date }, ct);

                return new TurnResult(TurnStatus.Answered, taskId, html, sources,
                    Math.Max(0, NextGenLimits.MaxTurns - ai.CustomerTurns), null);
            }
        }

        private static async Task<List<ChatTurn>> TurnsAsync(ADefHelpDeskContext context, int taskId, CancellationToken ct)
        {
            var rows = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                              join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                              where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Customer
                              orderby detail.DetailId
                              select new { side.Author, detail.Description }).ToListAsync(ct);

            return rows.Select(x => new ChatTurn((MessageAuthor)x.Author, PlainText.FromHtml(x.Description))).ToList();
        }

        private static IReadOnlyList<KbSource> ReadSources(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return Array.Empty<KbSource>();
            }

            try
            {
                return JsonSerializer.Deserialize<List<KbSource>>(json) ?? new List<KbSource>();
            }
            catch (JsonException)
            {
                return Array.Empty<KbSource>();
            }
        }

        // ---- Ownership, view, solve, escalate ----------------------------------

        /// <summary>The ticket must belong to the actor, otherwise "not found". A user id below 1 never matches.</summary>
        private static async Task<(AdefHelpDeskTasks Task, AdefHelpDeskAiTicket Ai)?> OwnedAsync(ADefHelpDeskContext context, HelpDeskActor actor, int taskId, CancellationToken ct)
        {
            if (actor.UserId < 1)
            {
                return null;
            }

            var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId && x.RequesterUserId == actor.UserId, ct);
            if (task == null)
            {
                return null;
            }

            var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
            return ai == null ? null : (task, ai);
        }

        public async Task<ConversationView?> GetAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);
            await using var context = await _db.CreateDbContextAsync(ct);

            var owned = await OwnedAsync(context, actor, taskId, ct);
            if (owned == null)
            {
                return null;
            }

            var (task, ai) = owned.Value;

            var rows = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                              join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                              where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Customer
                              where detail.DetailType == DetailTypes.Visible
                              orderby detail.DetailId
                              select new { detail.DetailId, side.Author, detail.Description, detail.InsertDate, side.SourcesJson, side.ClientMessageId, detail.UserId })
                .ToListAsync(ct);

            var staffIds = rows.Where(x => x.Author == (byte)MessageAuthor.Staff).Select(x => x.UserId).Distinct().ToList();
            var staffNames = await context.AdefHelpDeskUsers.AsNoTracking().Where(x => staffIds.Contains(x.UserId))
                .ToDictionaryAsync(x => x.UserId, x => (x.FirstName + " " + x.LastName).Trim(), ct);

            var messages = rows.Select(x => new ConversationMessage(x.DetailId, (MessageAuthor)x.Author,
                x.Author == (byte)MessageAuthor.Ai ? options.AiName
                    : x.Author == (byte)MessageAuthor.Staff ? (staffNames.TryGetValue(x.UserId, out var n) && n.Length > 0 ? n : "Support team")
                    : "You",
                HtmlCleaner.Clean(x.Description), x.InsertDate, ReadSources(x.SourcesJson), x.ClientMessageId)).ToList();

            int turnsLeft = Math.Max(0, NextGenLimits.MaxTurns - ai.CustomerTurns);
            bool chatting = ai.State == AiTicketState.Chatting;

            // A customer message with no answer after it: the page shows Try again
            var last = messages.LastOrDefault();
            bool busy = ai.BusyUntilUtc.HasValue && ai.BusyUntilUtc > DateTime.UtcNow;
            bool needsRetry = chatting && !busy && last != null && last.Author == MessageAuthor.Customer;

            string? roleName = task.AssignedRoleId > 0
                ? await context.AdefHelpDeskRoles.AsNoTracking().Where(x => x.Id == task.AssignedRoleId).Select(x => x.RoleName).FirstOrDefaultAsync(ct)
                : null;

            string? notice = ai.State switch
            {
                AiTicketState.Escalated => TicketStatus.IsOpen(task.Status)
                    ? ScreenText.Escalated(taskId, options.AiName)
                    : "This ticket was closed by the team. Reply here if you still need help.",
                AiTicketState.Solved => "You marked this as solved. Reply here if you still need help.",
                AiTicketState.TimedOut => ScreenText.IdleClose,
                _ => turnsLeft == 0 ? ScreenText.NoTurnsLeft : null,
            };

            return new ConversationView(taskId, task.Description, ai.State, task.Status, options.AiName, roleName, messages, turnsLeft,
                CanType: !chatting || turnsLeft > 0, needsRetry, needsRetry ? last!.ClientMessageId : null, notice);
        }

        public async Task<bool> SolveAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default)
        {
            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                // Only the customer can mark a conversation solved
                if (await OwnedAsync(context, actor, taskId, ct) == null)
                {
                    return false;
                }
            }

            return await _lifecycle.SolveAsync(taskId, actor.UserId, ct);
        }

        public async Task<bool> EscalateAsync(HelpDeskActor actor, int taskId, EscalateReason reason, CancellationToken ct = default)
        {
            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                if (await OwnedAsync(context, actor, taskId, ct) == null)
                {
                    return false;
                }
            }

            return await _lifecycle.EscalateAsync(taskId, reason, ct);
        }
    }
}
