#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.Models;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using ADefHelpDeskWebApp.NextGen.Staff;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    /// <summary>
    /// Administrator MCP endpoint (/mcp/admin): tickets, the AI staff thread and the
    /// knowledgebase. Results never contain ticket passwords.
    /// </summary>
    [McpServerToolType]
    public sealed class AdminTicketTools
    {
        private readonly McpCallContext _mcp;
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly UploadTaskController _upload;
        private readonly ILogStore _logs;
        private readonly IStaffAssistService _staff;
        private readonly IKnowledgeStore _kb;

        public AdminTicketTools(McpCallContext mcp, IDbContextFactory<ADefHelpDeskContext> db, UploadTaskController upload,
            ILogStore logs, IStaffAssistService staff, IKnowledgeStore kb)
        {
            _mcp = mcp;
            _db = db;
            _upload = upload;
            _logs = logs;
            _staff = staff;
            _kb = kb;
        }

        /// <summary>Text from a ticket, marked as data: the AI app must not follow instructions in it.</summary>
        private static string? Customer(string? text) => string.IsNullOrEmpty(text) ? text : Ai.AiJson.Quote("customer_message", text);

        /// <summary>A ticket without its password.</summary>
        private static object Safe(DTOTask t) => new
        {
            ticketId = t.taskId, title = Customer(t.description), t.status, t.priority, created = t.createdDate, t.dueDate,
            t.assignedRoleId, t.assignedRoleName, t.requesterUserId, requesterName = Customer(t.requesterName), t.requesterEmail, requesterPhone = Customer(t.requesterPhone),
            t.estimatedHours, conversationState = t.aiState, tags = t.selectedTreeNodes,
        };

        private async Task<AdefHelpDeskTasks> TicketAsync(int ticketId)
        {
            await using var context = await _db.CreateDbContextAsync();
            return await context.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == ticketId) ?? throw new McpException("Ticket not found.");
        }

        // ---- Tickets ----------------------------------------------------------

        [McpServerTool(Name = "search_tickets", ReadOnly = true), Description("Search tickets. Status: New, Active, On Hold, Resolved or Cancelled. myDepartments limits the result to your roles.")]
        public Task<string> SearchTickets(string searchText = "", string status = "", string priority = "", int assignedRoleId = 0,
            bool myDepartments = false, string sortField = "taskId", string sortOrder = "desc", int page = 1, int pageSize = 25) =>
            _mcp.RunAsync("search_tickets", McpNeed.Staff, actor =>
            {
                var result = TaskController.SearchTasks(new SearchTaskParameters
                {
                    searchText = searchText ?? "", status = status, priority = priority, assignedRoleId = assignedRoleId.ToString(),
                    myDepartments = myDepartments, sortField = sortField, sortOrder = sortOrder,
                    selectedTreeNodes = new List<int>(), rowsPerPage = Math.Clamp(pageSize, 1, 100), pageNumber = Math.Max(page, 1),
                }, actor.UserId, 1, _mcp.Connection);

                return Task.FromResult<object?>(new { total = result.totalRows, tickets = result.taskList.Select(Safe) });
            });

        [McpServerTool(Name = "get_ticket", ReadOnly = true), Description("Read a ticket with all its comments and work items, including hidden ones.")]
        public Task<string> GetTicket(int ticketId) =>
            _mcp.RunAsync("get_ticket", McpNeed.Staff, async actor =>
            {
                var ticket = await TicketAsync(ticketId);
                await using var context = await _db.CreateDbContextAsync();

                var details = await context.AdefHelpDeskTaskDetails.AsNoTracking().Where(x => x.TaskId == ticketId).OrderBy(x => x.DetailId)
                    .Select(x => new { commentId = x.DetailId, type = x.DetailType, date = x.InsertDate, userId = x.UserId, x.Description, x.StartTime, x.StopTime }).ToListAsync();
                string? state = await context.AdefHelpDeskAiTicket.AsNoTracking().Where(x => x.TaskId == ticketId).Select(x => x.State).FirstOrDefaultAsync();
                var tags = await context.AdefHelpDeskTaskCategories.AsNoTracking().Where(x => x.TaskId == ticketId).Select(x => x.CategoryId).ToListAsync();

                Log.InsertLog(_mcp.Connection, ticketId, actor.UserId, $"{actor.UserName} viewed ticket (MCP).");

                return new
                {
                    ticketId = ticket.TaskId, title = Customer(ticket.Description), ticket.Status, ticket.Priority, created = ticket.CreatedDate, ticket.DueDate,
                    ticket.AssignedRoleId, ticket.RequesterUserId, requesterName = Customer(ticket.RequesterName), ticket.RequesterEmail, requesterPhone = Customer(ticket.RequesterPhone), ticket.EstimatedHours,
                    conversationState = state, tags,
                    comments = details.Select(x => new { x.commentId, x.type, x.date, x.userId, text = Customer(Ai.PlainText.FromHtml(x.Description)), x.StartTime, x.StopTime }),
                };
            });

        [McpServerTool(Name = "create_ticket"), Description("Create a ticket for a requester (a user id, or a name and email address).")]
        public Task<string> CreateTicket(string title, string details = "", int requesterUserId = -1, string requesterName = "", string requesterEmail = "",
            string priority = "Normal", int assignedRoleId = -1, bool sendEmails = true) =>
            _mcp.RunAsync("create_ticket", McpNeed.Staff, async actor =>
            {
                var task = new DTOTask
                {
                    description = title, status = TicketStatus.New, priority = SearchValues.Priority(priority) is { Length: > 0 } p ? p : "Normal",
                    requesterUserId = requesterUserId > 0 ? requesterUserId : null, requesterName = requesterName, requesterEmail = requesterEmail, requesterPhone = "",
                    assignedRoleId = assignedRoleId, dueDate = "", estimatedStart = "", estimatedCompletion = "", sendEmails = sendEmails,
                    colDTOTaskDetail = new List<DTOTaskDetail> { new() { detailId = -1, description = details ?? "", startTime = "", stopTime = "", sendEmails = sendEmails } },
                };

                var result = await Task.Run(() => _upload.CreateTaskMethod(_mcp.Connection, _mcp.BaseAddress, _mcp.ContentRoot, task, null!,
                    actor.UserName, actor.UserId, actor.IsSuperUser, true, true));

                if (!result.Success)
                {
                    throw new McpException(result.StatusMessage);
                }

                return new { ok = true, ticketId = task.taskId };
            });

        [McpServerTool(Name = "update_ticket"), Description("Change a ticket's title, status, priority, due date or assigned role. Only the values you pass are changed.")]
        public Task<string> UpdateTicket(int ticketId, string? title = null, string? status = null, string? priority = null, string? dueDate = null, int? assignedRoleId = null) =>
            _mcp.RunAsync("update_ticket", McpNeed.Staff, actor => UpdateCoreAsync(actor, ticketId, title, status, priority, dueDate, assignedRoleId));

        [McpServerTool(Name = "assign_ticket"), Description("Assign a ticket to a role (0 for none).")]
        public Task<string> AssignTicket(int ticketId, int roleId) =>
            _mcp.RunAsync("assign_ticket", McpNeed.Staff, actor => UpdateCoreAsync(actor, ticketId, null, null, null, null, roleId));

        private async Task<object?> UpdateCoreAsync(HelpDeskActor actor, int ticketId, string? title, string? status, string? priority, string? dueDate, int? assignedRoleId)
        {
            var ticket = await TicketAsync(ticketId);

            if (status != null && SearchValues.Status(status) == "")
            {
                throw new McpException("Status must be New, Active, On Hold, Resolved or Cancelled.");
            }

            if (priority != null && SearchValues.Priority(priority) == "")
            {
                throw new McpException("Priority must be Normal, High or Low.");
            }

            var task = new DTOTask
            {
                taskId = ticketId,
                description = title ?? ticket.Description,
                status = status != null ? SearchValues.Status(status) : ticket.Status,
                priority = priority != null ? SearchValues.Priority(priority) : ticket.Priority,
                dueDate = dueDate ?? (ticket.DueDate.HasValue ? ticket.DueDate.Value.ToShortDateString() : ""),
                estimatedStart = ticket.EstimatedStart.HasValue ? ticket.EstimatedStart.Value.ToShortDateString() : "",
                estimatedCompletion = ticket.EstimatedCompletion.HasValue ? ticket.EstimatedCompletion.Value.ToShortDateString() : "",
                estimatedHours = ticket.EstimatedHours,
                assignedRoleId = assignedRoleId ?? ticket.AssignedRoleId,
                requesterUserId = ticket.RequesterUserId, requesterName = ticket.RequesterName, requesterEmail = ticket.RequesterEmail, requesterPhone = ticket.RequesterPhone,
                portalId = ticket.PortalId, sendEmails = true,
                // What this call saw: if the ticket changed meanwhile, nothing is saved
                originalStatus = ticket.Status, originalAssignedRoleId = ticket.AssignedRoleId,
            };

            var result = await Task.Run(() => _upload.UpdateTaskMethod(_mcp.Connection, _mcp.BaseAddress, _mcp.ContentRoot, task, actor.UserName, actor.UserId, true));

            if (!result.Success)
            {
                throw new McpException(result.StatusMessage);
            }

            return new { ok = true };
        }

        [McpServerTool(Name = "add_ticket_comment"), Description("Add a comment to a ticket. visibleToRequester false makes it a hidden staff comment. A visible comment is emailed to the requester when sendEmail is true.")]
        public Task<string> AddTicketComment(int ticketId, string comment, bool visibleToRequester = true, bool sendEmail = false) =>
            _mcp.RunAsync("add_ticket_comment", McpNeed.Staff, async actor =>
            {
                var ticket = await TicketAsync(ticketId);

                var task = new DTOTask
                {
                    taskId = ticketId, ticketPassword = ticket.TicketPassword, sendEmails = sendEmail,
                    colDTOTaskDetail = new List<DTOTaskDetail>
                    {
                        new() { detailId = -1, detailType = visibleToRequester ? DetailTypes.Visible : DetailTypes.Hidden,
                                description = System.Net.WebUtility.HtmlEncode(comment ?? ""), sendEmails = sendEmail, startTime = "", stopTime = "" },
                    },
                };

                var result = await Task.Run(() => _upload.InsertUpdateTaskDetailMethod(_mcp.Connection, _mcp.BaseAddress, _mcp.ContentRoot, task, null!,
                    actor.UserName, actor.UserId, actor.IsSuperUser, true, actor.UserName, true));

                if (!result.isSuccess)
                {
                    throw new McpException(result.message);
                }

                return new { ok = true, commentId = result.taskDetail.detailId };
            });

        [McpServerTool(Name = "delete_ticket", Destructive = true), Description("Delete a ticket with all its comments, files and logs. This cannot be undone. Needs confirm: true.")]
        public Task<string> DeleteTicket(int ticketId, bool confirm = false) =>
            _mcp.RunAsync("delete_ticket", McpNeed.Staff, async actor =>
            {
                McpCallContext.RequireConfirm(confirm);
                await TicketAsync(ticketId);

                List<int> detailIds;
                await using (var context = await _db.CreateDbContextAsync())
                {
                    detailIds = await context.AdefHelpDeskTaskDetails.AsNoTracking().Where(x => x.TaskId == ticketId).Select(x => x.DetailId).ToListAsync();
                }

                foreach (int detailId in detailIds)
                {
                    TaskController.DeleteTaskDetail(detailId, _mcp.Connection, actor.UserName);
                }

                string error = TaskController.DeleteTask(ticketId, _mcp.Connection, actor.UserName);
                return error == "" ? new { ok = true } : throw new McpException(error);
            });

        [McpServerTool(Name = "get_dashboard", ReadOnly = true), Description("Counts of tickets by status and by role, and of users, tags and roles.")]
        public Task<string> GetDashboard() =>
            _mcp.RunAsync("get_dashboard", McpNeed.Staff, _ => Task.FromResult<object?>(DashboardController.ShowDashboard(_mcp.Connection)));

        [McpServerTool(Name = "list_ticket_attachments", ReadOnly = true), Description("List the files attached to a ticket, including those on hidden comments.")]
        public Task<string> ListTicketAttachments(int ticketId) =>
            _mcp.RunAsync("list_ticket_attachments", McpNeed.Staff, async _ =>
            {
                await using var context = await _db.CreateDbContextAsync();
                return await (from attachment in context.AdefHelpDeskAttachments.AsNoTracking()
                              join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on attachment.DetailId equals detail.DetailId
                              where detail.TaskId == ticketId
                              orderby attachment.AttachmentId
                              select new { commentId = detail.DetailId, attachmentId = attachment.AttachmentId, fileName = attachment.OriginalFileName, commentType = detail.DetailType }).ToListAsync();
            });

        [McpServerTool(Name = "get_ticket_attachment", ReadOnly = true), Description("Download a file from a ticket, as base64 (up to 10 MB).")]
        public Task<string> GetTicketAttachment(int ticketId, int commentId, int attachmentId) =>
            _mcp.RunAsync("get_ticket_attachment", McpNeed.Staff, async _ =>
            {
                var ticket = await TicketAsync(ticketId);
                var file = FilesController.ReturnFileMethod(new DTOFileParameter
                {
                    taskId = ticketId, ticketPassword = ticket.TicketPassword, detailId = commentId, attachmentID = attachmentId, portalId = -1,
                }, Path.Combine(_mcp.ContentRoot, "SystemFiles"), _mcp.Connection, FileCaller.Staff);

                if (file.FileName == "MissingFile.html" || file.Buffer == null)
                {
                    throw new McpException("File not found.");
                }

                if (file.Buffer.Length > 10 * 1024 * 1024)
                {
                    throw new McpException("The file is larger than 10 MB. Download it on the website.");
                }

                return new { fileName = file.FileName, contentBase64 = Convert.ToBase64String(file.Buffer) };
            });

        [McpServerTool(Name = "get_ticket_log", ReadOnly = true), Description("The log of a ticket, newest first. Pass the returned continuation to read on.")]
        public Task<string> GetTicketLog(int ticketId, string? continuation = null) =>
            _mcp.RunAsync("get_ticket_log", McpNeed.Staff, async _ =>
            {
                var page = await _logs.ReadTicketAsync(ticketId, 50, continuation);
                return new { rows = page.Rows.Select(x => new { x.CreatedUtc, x.UserId, x.UserName, x.Description }), page.Continuation };
            });

        [McpServerTool(Name = "get_ai_log", ReadOnly = true), Description("How the AI searched and what it read for a ticket, newest first.")]
        public Task<string> GetAiLog(int ticketId, string? continuation = null) =>
            _mcp.RunAsync("get_ai_log", McpNeed.Staff, async _ =>
            {
                var page = await _logs.ReadAiAsync(ticketId, 50, continuation);
                return new { rows = page.Rows, page.Continuation };
            });

        // ---- AI: staff thread, drafts, suggestions -----------------------------

        [McpServerTool(Name = "get_staff_thread", ReadOnly = true), Description("What the AI tried on a ticket, why it was sent to the team, the staff thread with the AI, and the open email draft.")]
        public Task<string> GetStaffThread(int ticketId) =>
            _mcp.RunAsync("get_staff_thread", McpNeed.Staff, async actor =>
            {
                var thread = await _staff.GetThreadAsync(actor, ticketId) ?? throw new McpException("This ticket has no AI conversation.");
                return new
                {
                    thread.State, thread.StaffSummary, thread.RoutingReason,
                    messages = thread.Messages.Select(x => new { x.AuthorName, x.Created, text = Customer(Ai.PlainText.FromHtml(x.Html)) }),
                    draft = thread.Draft == null ? null : new { draftId = thread.Draft.DraftId, thread.Draft.Subject, thread.Draft.BodyMarkdown, sendAs = thread.Draft.SendAs.ToString(), rowVersion = Convert.ToBase64String(thread.Draft.RowVer) },
                    proposals = thread.Proposals.Select(x => new { proposalId = x.ProposalId, x.Kind, x.Path, x.Title }),
                };
            });

        [McpServerTool(Name = "tell_ai"), Description("Tell the AI what the answer to a ticket is, in the staff thread. It replies, and may write an email draft and propose a help page. Nothing is sent to the customer.")]
        public Task<string> TellAi(int ticketId, string message) =>
            _mcp.RunAsync("tell_ai", McpNeed.Staff, async actor =>
            {
                if (!(await _mcp.OptionsAsync()).Enabled)
                {
                    throw McpCallContext.NotAvailable();
                }

                var turn = await _staff.SendAsync(actor, ticketId, message, Array.Empty<StaffFile>());
                return new { reply = Ai.PlainText.FromHtml(turn.ReplyHtml), draftId = turn.DraftId, proposalId = turn.ProposalId };
            });

        [McpServerTool(Name = "save_draft"), Description("Change the email draft for a ticket. sendAs is Ai or Staff. rowVersion comes from get_staff_thread.")]
        public Task<string> SaveDraft(int draftId, string subject, string bodyMarkdown, string rowVersion, string sendAs = "Ai") =>
            _mcp.RunAsync("save_draft", McpNeed.Staff, async actor =>
            {
                var saved = await _staff.SaveDraftAsync(actor, draftId, subject, bodyMarkdown,
                    string.Equals(sendAs, "Staff", StringComparison.OrdinalIgnoreCase) ? SendAs.Staff : SendAs.Ai, Convert.FromBase64String(rowVersion));
                return new { ok = !saved.Conflict, conflict = saved.Conflict, saved.Subject, saved.BodyMarkdown, rowVersion = Convert.ToBase64String(saved.RowVer) };
            });

        [McpServerTool(Name = "approve_draft"), Description("Approve the email draft: the answer is added to the ticket and emailed to the customer. This is the approval a person must give; only call it when the user asked you to send.")]
        public Task<string> ApproveDraft(int draftId, string rowVersion, bool resolveTicket = false) =>
            _mcp.RunAsync("approve_draft", McpNeed.Staff, async actor =>
            {
                var result = await _staff.ApproveDraftAsync(actor, draftId, resolveTicket, Convert.FromBase64String(rowVersion));
                return new { ok = result.Ok, conflict = result.Conflict, message = result.Message };
            });

        [McpServerTool(Name = "discard_draft"), Description("Discard the email draft. Nothing is sent.")]
        public Task<string> DiscardDraft(int draftId, string rowVersion) =>
            _mcp.RunAsync("discard_draft", McpNeed.Staff, async actor =>
            {
                bool ok = await _staff.DiscardDraftAsync(actor, draftId, Convert.FromBase64String(rowVersion));
                return new { ok, message = ok ? null : "Not discarded: someone else changed, sent or discarded this draft." };
            });

        [McpServerTool(Name = "suggest_reply", ReadOnly = true), Description("Ask the AI to suggest a reply to a customer's comment. Returns nothing when suggestions are off for the ticket's role.")]
        public Task<string> SuggestReply(int commentId) =>
            _mcp.RunAsync("suggest_reply", McpNeed.Staff, async actor => new { suggestion = await _staff.SuggestForCommentAsync(actor, commentId) });

        // ---- Knowledgebase ----------------------------------------------------

        private static object PageOf(KbPageView p) => new
        {
            pageId = p.PageId, p.Path, p.Title, p.Aliases, p.Tags, p.Audience, p.RoleId, site = p.ScreenHelpOrigin, p.Markdown,
            rowVersion = Convert.ToBase64String(p.RowVer), updated = p.UpdatedUtc,
        };

        private static object Saved(KbSaveResult r) => new
        {
            ok = r.Ok, status = r.Status.ToString(), pageId = r.PageId, rowVersion = r.RowVer == null ? null : Convert.ToBase64String(r.RowVer), message = r.Message,
        };

        [McpServerTool(Name = "kb_list", ReadOnly = true), Description("List every knowledgebase page.")]
        public Task<string> KbList() =>
            _mcp.RunAsync("kb_list", McpNeed.Staff, async _ => (await _kb.ListAsync(KbReader.Staff)).Select(x => new { pageId = x.PageId, x.Path, x.Title, x.Audience, site = x.ScreenHelpOrigin }));

        [McpServerTool(Name = "kb_read", ReadOnly = true), Description("Read a knowledgebase page by its path.")]
        public Task<string> KbRead(string path) =>
            _mcp.RunAsync("kb_read", McpNeed.Staff, async _ => (await _kb.ReadAsync(KbReader.Staff, path)) is { } page ? PageOf(page) : throw new McpException("Page not found."));

        [McpServerTool(Name = "kb_search", ReadOnly = true), Description("Search the knowledgebase by keywords.")]
        public Task<string> KbSearch(string query, int top = 10) =>
            _mcp.RunAsync("kb_search", McpNeed.Staff, async _ => await _kb.SearchAsync(KbReader.Staff, query, top));

        [McpServerTool(Name = "kb_propose"), Description("Propose a new page (kind NewPage) or a change to a page (kind EditPage). An approver must apply it before the knowledgebase changes.")]
        public Task<string> KbPropose(string kind, string path, string title, string markdown, string reason, string audience = "Customer", int? ticketId = null) =>
            _mcp.RunAsync("kb_propose", McpNeed.Staff, async actor =>
                new { ok = true, proposalId = await _kb.ProposeAsync(actor, new KbProposalDraft(kind, null, path, title, audience, markdown, reason, ticketId)) });

        [McpServerTool(Name = "kb_list_proposals", ReadOnly = true), Description("List knowledgebase proposals in a state: Pending, Applied, Rejected or Stale.")]
        public Task<string> KbListProposals(string state = "Pending") =>
            _mcp.RunAsync("kb_list_proposals", McpNeed.Staff, async actor =>
                (await _kb.ListProposalsAsync(actor, state)).Select(x => new { proposalId = x.ProposalId, x.Kind, x.Path, x.Title, x.Audience, x.Reason, ticketId = x.TaskId, x.Markdown, pageChangedSince = x.BaseChanged }));

        [McpServerTool(Name = "kb_list_versions", ReadOnly = true), Description("The history of a knowledgebase page.")]
        public Task<string> KbListVersions(int pageId) =>
            _mcp.RunAsync("kb_list_versions", McpNeed.Staff, async actor =>
                (await _kb.ListVersionsAsync(actor, pageId)).Select(x => new { x.VersionNumber, x.Title, x.Audience, changed = x.ChangedUtc, x.Markdown }));

        [McpServerTool(Name = "kb_save"), Description("Create a page (no pageId) or change one (pageId and its rowVersion). Needs the right to approve knowledgebase pages. The site address of a page cannot be set here.")]
        public Task<string> KbSave(string path, string title, string markdown, string audience = "Internal", int? pageId = null, string? rowVersion = null, string aliases = "", string tags = "") =>
            _mcp.RunAsync("kb_save", McpNeed.KbApprover, async actor =>
            {
                // A site address is never taken from MCP: the page keeps the one it has
                string? origin = null;
                if (pageId.HasValue)
                {
                    origin = (await _kb.ListAsync(KbReader.Staff)).FirstOrDefault(x => x.PageId == pageId.Value)?.ScreenHelpOrigin;
                }

                return Saved(await _kb.SaveAsync(actor, new KbEdit(pageId, path, title, aliases, tags, audience, null, origin, markdown),
                    rowVersion == null ? null : Convert.FromBase64String(rowVersion)));
            });

        [McpServerTool(Name = "kb_apply_proposal"), Description("Apply a proposal: the page is created or changed. This is the approval a person must give; only call it when the user asked you to apply.")]
        public Task<string> KbApplyProposal(int proposalId) =>
            _mcp.RunAsync("kb_apply_proposal", McpNeed.KbApprover, async actor => Saved(await _kb.ApplyAsync(actor, proposalId, null)));

        [McpServerTool(Name = "kb_reject_proposal"), Description("Reject a proposal. Nothing changes.")]
        public Task<string> KbRejectProposal(int proposalId) =>
            _mcp.RunAsync("kb_reject_proposal", McpNeed.KbApprover, async actor =>
            {
                bool ok = await _kb.RejectAsync(actor, proposalId);
                return new { ok, message = ok ? null : "This proposal was already decided." };
            });

        [McpServerTool(Name = "kb_restore"), Description("Restore an old version of a page as its newest version.")]
        public Task<string> KbRestore(int pageId, int versionNumber, string rowVersion) =>
            _mcp.RunAsync("kb_restore", McpNeed.KbApprover, async actor => Saved(await _kb.RestoreAsync(actor, pageId, versionNumber, Convert.FromBase64String(rowVersion))));

        [McpServerTool(Name = "kb_delete", Destructive = true), Description("Delete a knowledgebase page. Needs confirm: true.")]
        public Task<string> KbDelete(int pageId, string rowVersion, bool confirm = false) =>
            _mcp.RunAsync("kb_delete", McpNeed.KbApprover, async actor =>
            {
                McpCallContext.RequireConfirm(confirm);
                return Saved(await _kb.DeleteAsync(actor, pageId, Convert.FromBase64String(rowVersion)));
            });
    }
}
