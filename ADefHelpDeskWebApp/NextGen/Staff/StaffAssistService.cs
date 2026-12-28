#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Staff
{
    public enum SendAs : byte { Ai = 1, Staff = 2 }

    public static class DraftState
    {
        public const string Draft = "Draft";
        public const string Approved = "Approved";
        public const string Discarded = "Discarded";
    }

    /// <summary>A file a staff member gives the AI. 10 MB each, 5 per message.</summary>
    public sealed record StaffFile(string FileName, string ContentType, byte[] Content);
    public sealed record StaffTurn(string ReplyHtml, int? DraftId, int? ProposalId);
    public sealed record DraftView(int DraftId, int TaskId, string Subject, string BodyMarkdown, SendAs SendAs, string State, byte[] RowVer, bool Conflict = false);
    public sealed record ApproveResult(bool Ok, bool Conflict, string? Message, DraftView? Latest);
    public sealed record StaffMessage(int DetailId, MessageAuthor Author, string AuthorName, string Html, DateTime Created);
    public sealed record StaffThreadView(int TaskId, string State, string? StaffSummary, string? RoutingReason, string AiName,
        IReadOnlyList<StaffMessage> Messages, DraftView? Draft, IReadOnlyList<KbProposalView> Proposals)
    {
        /// <summary>The customer's newest visible comment, for "Suggest a reply". Null when there is none.</summary>
        public int? LastCustomerCommentId { get; init; }

        /// <summary>What the customer was told: the conversation the customer sees, oldest first.</summary>
        public IReadOnlyList<StaffConversationMessage> Conversation { get; init; } = Array.Empty<StaffConversationMessage>();

        /// <summary>The requester's name, for "Email to ...".</summary>
        public string CustomerName { get; init; } = "";
    }

    public sealed record StaffConversationMessage(MessageAuthor Author, string AuthorName, string Html, DateTime Created, IReadOnlyList<KbSource> Sources);

    public interface IStaffAssistService
    {
        Task<StaffTurn> SendAsync(HelpDeskActor actor, int taskId, string text, IReadOnlyList<StaffFile> files, CancellationToken ct = default);
        Task<DraftView> SaveDraftAsync(HelpDeskActor actor, int draftId, string subject, string bodyMarkdown, SendAs sendAs, byte[] rowVer, CancellationToken ct = default);
        Task<ApproveResult> ApproveDraftAsync(HelpDeskActor actor, int draftId, bool resolveTicket, byte[] rowVer, CancellationToken ct = default);
        /// <summary>False when someone else changed, sent or discarded the draft first; it is then left as it is.</summary>
        Task<bool> DiscardDraftAsync(HelpDeskActor actor, int draftId, byte[] rowVer, CancellationToken ct = default);
        Task<string?> SuggestForCommentAsync(HelpDeskActor actor, int detailId, CancellationToken ct = default);
        /// <summary>What the AI tried, why the ticket was sent here, the staff thread and the open draft. Null for tickets without an AI row.</summary>
        Task<StaffThreadView?> GetThreadAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default);
    }

    /// <summary>
    /// The staff side: staff tell the AI the answer in a thread the customer cannot see,
    /// the AI drafts the email and proposes a help page, and a person approves both.
    /// Nothing reaches a customer from the AI, and no page changes, without approval.
    /// </summary>
    public sealed class StaffAssistService : IStaffAssistService
    {
        public const int MaxFiles = 5;
        public const int MaxFileBytes = 10 * 1024 * 1024;

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly IAiClientProvider _clients;
        private readonly IKnowledgeStore _kb;
        private readonly AiLogWriter _log;
        private readonly IConfiguration _config;

        public StaffAssistService(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, IAiClientProvider clients,
            IKnowledgeStore kb, AiLogWriter log, IConfiguration config)
        {
            _db = db;
            _settings = settings;
            _clients = clients;
            _kb = kb;
            _log = log;
            _config = config;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        private static void RequireStaff(HelpDeskActor actor)
        {
            if (!actor.IsStaff || actor.UserId < 1)
            {
                throw new UnauthorizedAccessException("Only staff can use the AI panel.");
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

        private static DraftView View(AdefHelpDeskAiDraft d, bool conflict = false) =>
            new(d.DraftId, d.TaskId, d.Subject, d.BodyMarkdown, (SendAs)d.SendAs, d.State, d.RowVer, conflict);

        // ---- Thread -----------------------------------------------------------

        public async Task<StaffThreadView?> GetThreadAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default)
        {
            RequireStaff(actor);
            var options = await _settings.GetAsync(ct);
            await using var context = await _db.CreateDbContextAsync(ct);

            var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
            if (ai == null)
            {
                return null;
            }

            var rows = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                              join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                              where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Staff
                              orderby detail.DetailId
                              select new { detail.DetailId, side.Author, detail.Description, detail.InsertDate, detail.UserId }).ToListAsync(ct);

            var userIds = rows.Select(x => x.UserId).Where(x => x > 0).Distinct().ToList();
            var names = await context.AdefHelpDeskUsers.AsNoTracking().Where(x => userIds.Contains(x.UserId))
                .ToDictionaryAsync(x => x.UserId, x => (x.FirstName + " " + x.LastName).Trim(), ct);

            var messages = rows.Select(x => new StaffMessage(x.DetailId, (MessageAuthor)x.Author,
                x.Author == (byte)MessageAuthor.Ai ? options.AiName : (names.TryGetValue(x.UserId, out var n) && n.Length > 0 ? n : "Staff"),
                HtmlCleaner.Clean(x.Description), x.InsertDate)).ToList();

            var draft = await context.AdefHelpDeskAiDraft.AsNoTracking()
                .Where(x => x.TaskId == taskId && x.State == DraftState.Draft).OrderByDescending(x => x.DraftId).FirstOrDefaultAsync(ct);

            var proposals = (await _kb.ListProposalsAsync(actor, KbProposalState.Pending, ct)).Where(x => x.TaskId == taskId).ToList();

            int? lastCustomer = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                                       join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                                       where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Customer && side.Author == (byte)MessageAuthor.Customer
                                       orderby detail.DetailId descending
                                       select (int?)detail.DetailId).FirstOrDefaultAsync(ct);

            // The conversation the customer sees
            var visible = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                                 join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                                 where detail.TaskId == taskId && side.Thread == (byte)MessageThread.Customer && detail.DetailType == DetailTypes.Visible
                                 orderby detail.DetailId
                                 select new { side.Author, detail.Description, detail.InsertDate, detail.UserId, side.SourcesJson }).ToListAsync(ct);

            var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);
            string customerName = task.RequesterName ?? "";

            if (task.RequesterUserId > 0)
            {
                var requester = await context.AdefHelpDeskUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == task.RequesterUserId, ct);
                if (requester != null)
                {
                    customerName = (requester.FirstName + " " + requester.LastName).Trim();
                }
            }

            var staffIds = visible.Where(x => x.Author == (byte)MessageAuthor.Staff).Select(x => x.UserId).Distinct().ToList();
            var staffNames = await context.AdefHelpDeskUsers.AsNoTracking().Where(x => staffIds.Contains(x.UserId))
                .ToDictionaryAsync(x => x.UserId, x => (x.FirstName + " " + x.LastName).Trim(), ct);

            var conversation = visible.Select(x => new StaffConversationMessage((MessageAuthor)x.Author,
                x.Author == (byte)MessageAuthor.Ai ? options.AiName
                    : x.Author == (byte)MessageAuthor.Staff ? (staffNames.TryGetValue(x.UserId, out var staffName) && staffName.Length > 0 ? staffName : "Staff")
                    : (customerName.Length > 0 ? customerName : "Customer"),
                HtmlCleaner.Clean(x.Description), x.InsertDate, ReadSources(x.SourcesJson))).ToList();

            return new StaffThreadView(taskId, ai.State, ai.StaffSummary, ai.RoutingReason, options.AiName, messages,
                draft == null ? null : View(draft), proposals)
            {
                LastCustomerCommentId = lastCustomer,
                Conversation = conversation,
                CustomerName = customerName,
            };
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

        // ---- Send -------------------------------------------------------------

        private sealed class AssistJson
        {
            public string? Reply { get; set; }
            public DraftJson? Draft { get; set; }
            public ProposalJson? Proposal { get; set; }
        }

        private sealed class DraftJson
        {
            public string? Subject { get; set; }
            public string? BodyMarkdown { get; set; }
        }

        private sealed class ProposalJson
        {
            public string? Kind { get; set; }
            public string? Path { get; set; }
            public string? Title { get; set; }
            public string? Audience { get; set; }
            public string? Markdown { get; set; }
            public string? Reason { get; set; }
        }

        private static bool IsText(StaffFile file)
        {
            string ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            return (file.ContentType ?? "").StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || ext is ".txt" or ".md" or ".csv" or ".log" or ".json" or ".xml" or ".htm" or ".html";
        }

        private static bool IsImage(StaffFile file) =>
            (file.ContentType ?? "").ToLowerInvariant() is "image/png" or "image/jpeg" or "image/gif" or "image/webp";

        public async Task<StaffTurn> SendAsync(HelpDeskActor actor, int taskId, string text, IReadOnlyList<StaffFile> files, CancellationToken ct = default)
        {
            RequireStaff(actor);
            var options = await _settings.GetAsync(ct);

            if (string.IsNullOrWhiteSpace(text) && files.Count == 0)
            {
                throw new ArgumentException("Type a message for the AI.");
            }

            if (files.Count > MaxFiles)
            {
                throw new ArgumentException($"At most {MaxFiles} files can be sent with one message.");
            }

            if (files.Any(x => x.Content.Length > MaxFileBytes))
            {
                throw new ArgumentException("Each file can be up to 10 MB.");
            }

            string ticketText;
            string? summary;
            string? reason;
            var history = new List<ChatTurn>();

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var ai = await context.AdefHelpDeskAiTicket.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct)
                    ?? throw new InvalidOperationException("This ticket has no AI conversation.");
                summary = ai.StaffSummary;
                reason = ai.RoutingReason;

                var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == taskId, ct);

                var rows = await (from side in context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                                  join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on side.DetailId equals detail.DetailId
                                  where detail.TaskId == taskId
                                  orderby detail.DetailId
                                  select new { side.Author, side.Thread, detail.Description }).ToListAsync(ct);

                var ticket = new StringBuilder();
                ticket.AppendLine("Title: " + task.Description);
                foreach (var row in rows.Where(x => x.Thread == (byte)MessageThread.Customer))
                {
                    string who = row.Author == (byte)MessageAuthor.Ai ? options.AiName : row.Author == (byte)MessageAuthor.Staff ? "Staff" : "Customer";
                    ticket.AppendLine($"{who}: {PlainText.FromHtml(row.Description)}");
                }
                ticketText = ticket.Length > 12000 ? ticket.ToString(0, 12000) + "\n[cut]" : ticket.ToString();

                history = rows.Where(x => x.Thread == (byte)MessageThread.Staff)
                    .Select(x => new ChatTurn((MessageAuthor)x.Author, PlainText.FromHtml(x.Description))).ToList();

                // Save the staff member's message first
                string fileNote = files.Count == 0 ? "" : "\n\nFiles: " + string.Join(", ", files.Select(x => x.FileName));
                TicketLifecycle.AddMessage(context, taskId, actor.UserId, MessageAuthor.Staff, MessageThread.Staff,
                    MarkdownRenderer.TextToHtml((text ?? "").Trim() + fileNote));
                await TicketLifecycle.SaveMessagesAsync(context, ct);
            }

            // ---- Ask the AI
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, Prompts.StaffAssist(options.AiName, AppName())),
                new(ChatRole.User, AiJson.Quote("ticket", ticketText)
                    + (string.IsNullOrWhiteSpace(summary) ? "" : "\nSummary written when the ticket was sent to the team: " + summary)
                    + (string.IsNullOrWhiteSpace(reason) ? "" : "\nWhy it was sent to this team: " + reason)),
                new(ChatRole.Assistant, "I have read the ticket."),
            };

            foreach (var turn in history)
            {
                messages.Add(new ChatMessage(turn.Author == MessageAuthor.Ai ? ChatRole.Assistant : ChatRole.User, turn.Text));
            }

            // Images and plain text are read by the AI; other types are listed by name
            var contents = new List<AIContent> { new TextContent(string.IsNullOrWhiteSpace(text) ? "(see the files)" : text.Trim()) };
            var listed = new List<string>();

            foreach (var file in files)
            {
                if (IsImage(file))
                {
                    contents.Add(new DataContent(file.Content, file.ContentType));
                }
                else if (IsText(file))
                {
                    string body = Encoding.UTF8.GetString(file.Content);
                    contents.Add(new TextContent(AiJson.Quote("file", $"name: {file.FileName}\n\n{(body.Length > 40000 ? body.Substring(0, 40000) + "\n[cut]" : body)}")));
                }
                else
                {
                    listed.Add(file.FileName);
                }
            }

            if (listed.Count > 0)
            {
                contents.Add(new TextContent("Files attached that you cannot read (names only): " + string.Join(", ", listed)));
            }

            messages.Add(new ChatMessage(ChatRole.User, contents));

            var tools = new List<AIFunction>();
            if (options.KnowledgebaseEnabled)
            {
                tools.Add(AIFunctionFactory.Create(async (string query, int top = 8) =>
                {
                    var hits = await _kb.SearchAsync(KbReader.Staff, query, Math.Clamp(top, 1, 8), ct);
                    return JsonSerializer.Serialize(hits.Select(x => new { path = x.Path, title = x.Title, audience = x.Audience, snippet = x.Snippet }));
                }, "kb_search", "Search the help pages (customer and internal) by keywords."));

                tools.Add(AIFunctionFactory.Create(async (string path) =>
                {
                    var page = await _kb.ReadAsync(KbReader.Staff, path, ct);
                    return page == null ? "Not found." : AiJson.Quote("page", $"path: {page.Path}\ntitle: {page.Title}\naudience: {page.Audience}\n\n{page.Markdown}");
                }, "kb_read", "Read one help page by its path."));
            }

            var (provider, model) = await _clients.DescribeAsync(ct);
            var watch = Stopwatch.StartNew();
            AssistJson? parsed;
            string raw;
            string outcome = "ok";
            long inputTokens = 0, outputTokens = 0;

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(120));

                var client = await _clients.GetAsync(ct);
                var result = await AiToolLoop.RunAsync(client, messages, tools, 6, 12000, null, timeout.Token);
                inputTokens = result.InputTokens;
                outputTokens = result.OutputTokens;
                raw = result.Text ?? "";
                parsed = AiJson.Read<AssistJson>(raw);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                outcome = "error: " + AiErrors.Describe(ex);
                await _log.WriteAsync(taskId, new[] { new AiLogEntry(taskId, "staff", "", "", provider, model, 0, 0, watch.ElapsedMilliseconds, outcome, DateTime.UtcNow) }, CancellationToken.None);
                throw new InvalidOperationException("The AI could not answer just now. Your message is saved; try again in a moment.", ex);
            }

            await _log.WriteAsync(taskId, new[] { new AiLogEntry(taskId, "staff", "", "", provider, model, (int)inputTokens, (int)outputTokens, watch.ElapsedMilliseconds, outcome, DateTime.UtcNow) }, CancellationToken.None);

            string reply = string.IsNullOrWhiteSpace(parsed?.Reply) ? raw.Trim() : parsed!.Reply!.Trim();
            string replyHtml = MarkdownRenderer.ToHtml(reply);
            int? draftId = null;
            int? proposalId = null;

            draftId = await SaveAiReplyAsync(actor, taskId, replyHtml, parsed?.Draft, ct);

            // A page proposal. It never carries a site address, and staff must apply it.
            if (options.KnowledgebaseEnabled && parsed?.Proposal != null && !string.IsNullOrWhiteSpace(parsed.Proposal.Markdown) && !string.IsNullOrWhiteSpace(parsed.Proposal.Path))
            {
                try
                {
                    proposalId = await _kb.ProposeAsync(actor, new KbProposalDraft(
                        parsed.Proposal.Kind == KbProposalKind.EditPage ? KbProposalKind.EditPage : KbProposalKind.NewPage,
                        null, parsed.Proposal.Path!, parsed.Proposal.Title ?? parsed.Proposal.Path!, parsed.Proposal.Audience ?? KbAudience.Customer,
                        parsed.Proposal.Markdown!, parsed.Proposal.Reason ?? "Learned from ticket #" + taskId, taskId), ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    proposalId = null;
                }
            }

            return new StaffTurn(replyHtml, draftId, proposalId);
        }

        /// <summary>
        /// Saves the AI's reply and its draft. A ticket has one open draft: the lock stops two
        /// answers from both adding one. When the draft was saved, sent or discarded while the AI
        /// was writing, the work starts again with fresh rows, so a sent draft is never changed.
        /// </summary>
        private async Task<int?> SaveAiReplyAsync(HelpDeskActor actor, int taskId, string replyHtml, DraftJson? newDraft, CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                await using var context = await _db.CreateDbContextAsync(ct);
                await using var transaction = await context.Database.BeginTransactionAsync(ct);

                await context.Database.ExecuteSqlRawAsync(
                    "EXEC sp_getapplock @Resource = {0}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000",
                    new object[] { "ADefHelpDesk-Draft-" + taskId }, ct);

                TicketLifecycle.AddMessage(context, taskId, 0, MessageAuthor.Ai, MessageThread.Staff, replyHtml);
                AdefHelpDeskAiDraft? draft = null;

                // One open draft per ticket: a new draft replaces the text of the open one
                if (newDraft != null && !string.IsNullOrWhiteSpace(newDraft.BodyMarkdown))
                {
                    draft = await context.AdefHelpDeskAiDraft.FirstOrDefaultAsync(x => x.TaskId == taskId && x.State == DraftState.Draft, ct);

                    if (draft == null)
                    {
                        draft = new AdefHelpDeskAiDraft
                        {
                            TaskId = taskId,
                            SendAs = (byte)SendAs.Ai,
                            State = DraftState.Draft,
                            CreatedByUserId = actor.UserId,
                            CreatedUtc = DateTime.UtcNow,
                        };
                        context.AdefHelpDeskAiDraft.Add(draft);
                    }

                    string subject = string.IsNullOrWhiteSpace(newDraft.Subject) ? $"About your Help Desk ticket (#{taskId})" : newDraft.Subject.Trim();
                    draft.Subject = subject.Length > 200 ? subject.Substring(0, 200) : subject;
                    draft.BodyMarkdown = newDraft.BodyMarkdown.Trim();
                }

                try
                {
                    await TicketLifecycle.SaveMessagesAsync(context, ct);
                    await transaction.CommitAsync(ct);
                    return draft?.DraftId;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 5)
                {
                    await transaction.RollbackAsync(ct);
                }
            }
        }

        // ---- Drafts -----------------------------------------------------------

        /// <summary>What to tell someone whose change was refused, by the draft as it is now.</summary>
        public static string ConflictText(DraftView? latest) =>
            latest != null && latest.State == DraftState.Draft
                ? "Someone else changed this draft. Here is the latest version."
                : "Someone else already sent or discarded this draft.";

        public async Task<DraftView> SaveDraftAsync(HelpDeskActor actor, int draftId, string subject, string bodyMarkdown, SendAs sendAs, byte[] rowVer, CancellationToken ct = default)
        {
            RequireStaff(actor);
            await using var context = await _db.CreateDbContextAsync(ct);
            var draft = await context.AdefHelpDeskAiDraft.FirstOrDefaultAsync(x => x.DraftId == draftId, ct)
                ?? throw new KeyNotFoundException("The draft no longer exists.");

            if (draft.State != DraftState.Draft || !draft.RowVer.SequenceEqual(rowVer))
            {
                return View(draft, conflict: true);
            }

            draft.Subject = (subject ?? "").Trim() is { Length: > 0 } s ? (s.Length > 200 ? s.Substring(0, 200) : s) : draft.Subject;
            draft.BodyMarkdown = bodyMarkdown ?? "";
            draft.SendAs = (byte)(sendAs == SendAs.Staff ? SendAs.Staff : SendAs.Ai);

            try
            {
                await context.SaveChangesAsync(ct);
                return View(draft);
            }
            catch (DbUpdateConcurrencyException)
            {
                await using var fresh = await _db.CreateDbContextAsync(ct);
                return View(await fresh.AdefHelpDeskAiDraft.AsNoTracking().FirstAsync(x => x.DraftId == draftId, ct), conflict: true);
            }
        }

        /// <summary>
        /// Approving saves the visible comment, the outbox row and the draft state in one
        /// transaction. Two approvals at once: only one wins; the other gets a conflict.
        /// </summary>
        public async Task<ApproveResult> ApproveDraftAsync(HelpDeskActor actor, int draftId, bool resolveTicket, byte[] rowVer, CancellationToken ct = default)
        {
            RequireStaff(actor);
            var options = await _settings.GetAsync(ct);
            string appName = AppName();

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            var draft = await context.AdefHelpDeskAiDraft.FirstOrDefaultAsync(x => x.DraftId == draftId, ct);
            if (draft == null)
            {
                return new ApproveResult(false, false, "The draft no longer exists.", null);
            }

            if (draft.State != DraftState.Draft || !draft.RowVer.SequenceEqual(rowVer))
            {
                var current = View(draft, true);
                return new ApproveResult(false, true, ConflictText(current), current);
            }

            if (string.IsNullOrWhiteSpace(draft.BodyMarkdown))
            {
                return new ApproveResult(false, false, "The draft is empty.", View(draft));
            }

            var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == draft.TaskId, ct);
            bool asStaff = draft.SendAs == (byte)SendAs.Staff;
            string senderName = asStaff ? actor.DisplayName : options.AiName;

            draft.State = DraftState.Approved;
            draft.ApprovedByUserId = actor.UserId;

            // The visible comment on the ticket
            string answerHtml = MarkdownRenderer.ToHtml(draft.BodyMarkdown);
            TicketLifecycle.AddMessage(context, draft.TaskId, asStaff ? actor.UserId : 0, asStaff ? MessageAuthor.Staff : MessageAuthor.Ai,
                MessageThread.Customer, answerHtml);

            // The email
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
                string link = string.IsNullOrEmpty(options.PublicBaseUrl) ? ""
                    : $"<p><a href=\"{options.PublicBaseUrl}/{task.TaskId}/{WebUtility.UrlEncode(task.TicketPassword)}\">View your ticket #{task.TaskId}</a></p>";
                string signature = asStaff
                    ? $"{WebUtility.HtmlEncode(senderName)}, {WebUtility.HtmlEncode(appName)}"
                    : $"{WebUtility.HtmlEncode(senderName)}, AI assistant for {WebUtility.HtmlEncode(appName)}";

                await Outbox.AddAsync(context, task.TaskId, $"draft-{draft.DraftId}", email!, name, senderName, draft.Subject,
                    $"<p>Hello {WebUtility.HtmlEncode(name)},</p>{answerHtml}<p>{signature}</p>{link}", ct);
            }

            bool notResolved = false;

            if (resolveTicket)
            {
                int changed = await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_Tasks SET Status = {0} WHERE TaskID = {1} AND Status = {2}",
                    new object[] { TicketStatus.Resolved, task.TaskId, task.Status }, ct);
                notResolved = changed == 0;
            }

            try
            {
                await TicketLifecycle.SaveMessagesAsync(context, ct);
                await transaction.CommitAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Lost the race with another approval (row version or the unique dedupe key)
                await transaction.RollbackAsync(ct);
                await using var fresh = await _db.CreateDbContextAsync(ct);
                var latest = await fresh.AdefHelpDeskAiDraft.AsNoTracking().FirstOrDefaultAsync(x => x.DraftId == draftId, ct);
                var current = latest == null ? null : View(latest, true);
                return new ApproveResult(false, true, ConflictText(current), current);
            }

            Log.InsertLog(Connection, task.TaskId, actor.UserId, $"{actor.UserName} approved the answer to the customer (sent as {senderName}).");

            // Staff answered: the team follows up from here, not the AI
            NextGenServices.Lifecycle?.OnTicketUpdated(task.TaskId);

            return new ApproveResult(true, false,
                notResolved ? "The answer was sent, but the ticket was not resolved because someone changed it." : null, View(draft));
        }

        public async Task<bool> DiscardDraftAsync(HelpDeskActor actor, int draftId, byte[] rowVer, CancellationToken ct = default)
        {
            RequireStaff(actor);
            await using var context = await _db.CreateDbContextAsync(ct);
            var draft = await context.AdefHelpDeskAiDraft.FirstOrDefaultAsync(x => x.DraftId == draftId && x.State == DraftState.Draft, ct);

            if (draft == null || !draft.RowVer.SequenceEqual(rowVer))
            {
                return false;
            }

            draft.State = DraftState.Discarded;

            try
            {
                await context.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Someone else changed it; leave theirs
                return false;
            }
        }

        // ---- Suggestions ------------------------------------------------------

        private sealed class SuggestionJson
        {
            public string? Suggestion { get; set; }
        }

        /// <summary>A suggested reply to a customer's comment, or null when suggestions are off for this ticket's role.</summary>
        public async Task<string?> SuggestForCommentAsync(HelpDeskActor actor, int detailId, CancellationToken ct = default)
        {
            RequireStaff(actor);
            var options = await _settings.GetAsync(ct);

            if (!options.Enabled || options.SuggestOnComments == SuggestMode.Off || !options.Ai.IsComplete)
            {
                return null;
            }

            string ticketText;
            string comment;
            int taskId;

            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var detail = await context.AdefHelpDeskTaskDetails.AsNoTracking().FirstOrDefaultAsync(x => x.DetailId == detailId, ct);
                if (detail == null || detail.DetailType != DetailTypes.Visible)
                {
                    return null;
                }

                var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == detail.TaskId, ct);
                taskId = task.TaskId;

                // Only for comments written by the customer
                if (detail.UserId > 0 && detail.UserId != task.RequesterUserId)
                {
                    return null;
                }

                if (options.SuggestOnComments == SuggestMode.Roles
                    && !await context.AdefHelpDeskAiRole.AnyAsync(x => x.RoleId == task.AssignedRoleId && x.SuggestOnComments, ct))
                {
                    return null;
                }

                var visible = await context.AdefHelpDeskTaskDetails.AsNoTracking()
                    .Where(x => x.TaskId == task.TaskId && x.DetailType == DetailTypes.Visible && x.DetailId < detailId)
                    .OrderBy(x => x.DetailId).Select(x => x.Description).ToListAsync(ct);

                var text = new StringBuilder("Title: " + task.Description + "\n");
                foreach (string item in visible)
                {
                    text.AppendLine("- " + PlainText.FromHtml(item));
                }

                ticketText = text.Length > 8000 ? text.ToString(0, 8000) : text.ToString();
                comment = PlainText.FromHtml(detail.Description);
            }

            var tools = new List<AIFunction>();
            if (options.KnowledgebaseEnabled)
            {
                tools.Add(AIFunctionFactory.Create(async (string query, int top = 8) =>
                    JsonSerializer.Serialize((await _kb.SearchAsync(KbReader.Staff, query, Math.Clamp(top, 1, 8), ct)).Select(x => new { path = x.Path, title = x.Title, snippet = x.Snippet })),
                    "kb_search", "Search the help pages by keywords."));
                tools.Add(AIFunctionFactory.Create(async (string path) =>
                    (await _kb.ReadAsync(KbReader.Staff, path, ct)) is { } page ? AiJson.Quote("page", page.Markdown) : "Not found.",
                    "kb_read", "Read one help page by its path."));
            }

            var (provider, model) = await _clients.DescribeAsync(ct);
            var watch = Stopwatch.StartNew();

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(90));

                var client = await _clients.GetAsync(ct);
                var result = await AiToolLoop.RunAsync(client, new List<ChatMessage>
                {
                    new(ChatRole.System, Prompts.CommentSuggestion(options.AiName, AppName())),
                    new(ChatRole.User, AiJson.Quote("ticket", ticketText) + "\n" + AiJson.Quote("customer_message", comment)),
                }, tools, 4, 6000, null, timeout.Token);

                await _log.WriteAsync(taskId, new[] { new AiLogEntry(taskId, "suggest", "", "", provider, model, (int)result.InputTokens, (int)result.OutputTokens, watch.ElapsedMilliseconds, "ok", DateTime.UtcNow) }, CancellationToken.None);

                string? suggestion = AiJson.Read<SuggestionJson>(result.Text)?.Suggestion?.Trim();
                return string.IsNullOrEmpty(suggestion) ? null : suggestion;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await _log.WriteAsync(taskId, new[] { new AiLogEntry(taskId, "suggest", "", "", provider, model, 0, 0, watch.ElapsedMilliseconds, "error: " + AiErrors.Describe(ex), DateTime.UtcNow) }, CancellationToken.None);
                return null;
            }
        }
    }
}
