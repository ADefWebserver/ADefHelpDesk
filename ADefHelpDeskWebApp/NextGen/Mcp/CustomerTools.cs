#nullable enable
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Models;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    /// <summary>
    /// The customer MCP endpoint (/mcp/customer). The same limits as the page apply,
    /// because these tools call the same services. A customer only reaches their own
    /// tickets, and only comments marked visible.
    /// </summary>
    [McpServerToolType]
    public sealed class CustomerTools
    {
        private const int MaxAttachmentBytes = 10 * 1024 * 1024;

        private readonly McpCallContext _mcp;
        private readonly IConversationService _conversations;
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly UploadTaskController _upload;
        private readonly UserManager<ApplicationUser> _userManager;

        public CustomerTools(McpCallContext mcp, IConversationService conversations, IDbContextFactory<ADefHelpDeskContext> db,
            UploadTaskController upload, UserManager<ApplicationUser> userManager)
        {
            _mcp = mcp;
            _conversations = conversations;
            _db = db;
            _upload = upload;
            _userManager = userManager;
        }

        private static object Turn(TurnResult result) => new
        {
            status = result.Status.ToString(),
            ticketId = result.TaskId,
            answerHtml = result.AnswerHtml,
            sources = result.Sources.Select(x => new { x.Path, x.Title }),
            repliesLeft = result.TurnsLeft,
            message = result.Message,
        };

        /// <summary>The caller's own ticket, or an error that says the same for "missing" and "not yours".</summary>
        private async Task<AdefHelpDeskTasks> OwnTicketAsync(HelpDeskActor actor, int ticketId)
        {
            await using var context = await _db.CreateDbContextAsync();
            return await context.AdefHelpDeskTasks.AsNoTracking()
                .FirstOrDefaultAsync(x => x.TaskId == ticketId && x.RequesterUserId == actor.UserId && actor.UserId > 0)
                ?? throw new McpException("Ticket not found.");
        }

        [McpServerTool(Name = "ask_question"), Description("Ask the help desk a new question. A ticket is created and the AI answers from the help pages. Limits: 2 open tickets, 4,000 characters, a daily limit.")]
        public Task<string> AskQuestion([Description("The question, up to 4,000 characters")] string question) =>
            _mcp.RunAsync("ask_question", McpNeed.AnyUser, async actor =>
            {
                if (!(await _mcp.OptionsAsync()).Enabled)
                {
                    throw McpCallContext.NotAvailable();
                }

                return Turn(await _conversations.StartAsync(actor, Guid.NewGuid(), question));
            });

        [McpServerTool(Name = "reply_to_conversation"), Description("Reply in one of your conversations. Up to 10 replies get an AI answer; after that choose mark_solved or send_to_team.")]
        public Task<string> ReplyToConversation(int ticketId, [Description("Your reply, up to 4,000 characters")] string message) =>
            _mcp.RunAsync("reply_to_conversation", McpNeed.AnyUser, async actor =>
            {
                if (!(await _mcp.OptionsAsync()).Enabled)
                {
                    throw McpCallContext.NotAvailable();
                }

                return Turn(await _conversations.ReplyAsync(actor, ticketId, Guid.NewGuid(), message));
            });

        [McpServerTool(Name = "mark_solved"), Description("Say that the answer solved it. The ticket is closed.")]
        public Task<string> MarkSolved(int ticketId) =>
            _mcp.RunAsync("mark_solved", McpNeed.AnyUser, async actor =>
                await _conversations.SolveAsync(actor, ticketId) ? new { ok = true } : throw new McpException("Ticket not found."));

        [McpServerTool(Name = "send_to_team"), Description("Send a conversation to the support team. They follow up by email.")]
        public Task<string> SendToTeam(int ticketId) =>
            _mcp.RunAsync("send_to_team", McpNeed.AnyUser, async actor =>
                await _conversations.EscalateAsync(actor, ticketId, EscalateReason.CustomerAsked) ? new { ok = true } : throw new McpException("Ticket not found."));

        [McpServerTool(Name = "list_my_tickets", ReadOnly = true), Description("List your tickets, newest first.")]
        public Task<string> ListMyTickets([Description("Only tickets that are still open")] bool openOnly = false) =>
            _mcp.RunAsync("list_my_tickets", McpNeed.AnyUser, async actor =>
                (await _conversations.ListMineAsync(actor, openOnly)).Select(x => new { ticketId = x.TaskId, x.Title, x.Status, conversationState = x.AiState }));

        [McpServerTool(Name = "get_my_ticket", ReadOnly = true), Description("Read one of your tickets with its visible comments.")]
        public Task<string> GetMyTicket(int ticketId) =>
            _mcp.RunAsync("get_my_ticket", McpNeed.AnyUser, async actor =>
            {
                var ticket = await OwnTicketAsync(actor, ticketId);
                await using var context = await _db.CreateDbContextAsync();

                var comments = await context.AdefHelpDeskTaskDetails.AsNoTracking()
                    .Where(x => x.TaskId == ticketId && x.DetailType == DetailTypes.Visible)
                    .OrderBy(x => x.DetailId)
                    .Select(x => new { commentId = x.DetailId, x.InsertDate, x.UserId, x.Description }).ToListAsync();

                string? state = await context.AdefHelpDeskAiTicket.AsNoTracking().Where(x => x.TaskId == ticketId).Select(x => x.State).FirstOrDefaultAsync();

                // No ticket password, and no hidden comments
                return new
                {
                    ticketId = ticket.TaskId, title = ticket.Description, ticket.Status, ticket.Priority, created = ticket.CreatedDate,
                    conversationState = state,
                    comments = comments.Select(x => new { x.commentId, date = x.InsertDate, byMe = x.UserId == actor.UserId, text = Ai.PlainText.FromHtml(x.Description) }),
                };
            });

        [McpServerTool(Name = "add_comment"), Description("Add a comment to one of your tickets. The team is told. Not for conversations the AI is still answering: use reply_to_conversation there.")]
        public Task<string> AddComment(int ticketId, string comment) =>
            _mcp.RunAsync("add_comment", McpNeed.AnyUser, actor => AddCommentCoreAsync(actor, ticketId, comment, null));

        [McpServerTool(Name = "list_attachments", ReadOnly = true), Description("List the files attached to the visible comments of one of your tickets.")]
        public Task<string> ListAttachments(int ticketId) =>
            _mcp.RunAsync("list_attachments", McpNeed.AnyUser, async actor =>
            {
                await OwnTicketAsync(actor, ticketId);
                await using var context = await _db.CreateDbContextAsync();

                return await (from attachment in context.AdefHelpDeskAttachments.AsNoTracking()
                              join detail in context.AdefHelpDeskTaskDetails.AsNoTracking() on attachment.DetailId equals detail.DetailId
                              where detail.TaskId == ticketId && detail.DetailType == DetailTypes.Visible
                              orderby attachment.AttachmentId
                              select new { commentId = detail.DetailId, attachmentId = attachment.AttachmentId, fileName = attachment.OriginalFileName }).ToListAsync();
            });

        [McpServerTool(Name = "get_attachment", ReadOnly = true), Description("Download a file from one of your tickets, as base64.")]
        public Task<string> GetAttachment(int ticketId, int commentId, int attachmentId) =>
            _mcp.RunAsync("get_attachment", McpNeed.AnyUser, async actor =>
            {
                var ticket = await OwnTicketAsync(actor, ticketId);

                // The same check as a ticket link: visible comments only, and ticket, comment and file must belong together
                var file = FilesController.ReturnFileMethod(new DTOFileParameter
                {
                    taskId = ticketId, ticketPassword = ticket.TicketPassword, detailId = commentId, attachmentID = attachmentId, portalId = -1,
                }, Path.Combine(_mcp.ContentRoot, "SystemFiles"), _mcp.Connection, FileCaller.TicketLink);

                if (file.FileName == "MissingFile.html" || file.Buffer == null)
                {
                    throw new McpException("File not found.");
                }

                if (file.Buffer.Length > MaxAttachmentBytes)
                {
                    throw new McpException("The file is larger than 10 MB. Download it on the website.");
                }

                return new { fileName = file.FileName, contentBase64 = Convert.ToBase64String(file.Buffer) };
            });

        [McpServerTool(Name = "add_attachment"), Description("Attach a file to one of your tickets, with a comment. The file is given as base64, up to 10 MB.")]
        public Task<string> AddAttachment(int ticketId, string fileName, string contentBase64, string comment = "") =>
            _mcp.RunAsync("add_attachment", McpNeed.AnyUser, actor =>
            {
                byte[] content;
                try
                {
                    content = Convert.FromBase64String(contentBase64 ?? "");
                }
                catch (FormatException)
                {
                    throw new McpException("contentBase64 is not valid base64.");
                }

                if (content.Length == 0 || content.Length > MaxAttachmentBytes)
                {
                    throw new McpException("The file must be between 1 byte and 10 MB.");
                }

                string name = Path.GetFileName(fileName ?? "");
                var stream = new MemoryStream(content);
                var file = new FormFile(stream, 0, content.Length, name, name);
                return AddCommentCoreAsync(actor, ticketId, string.IsNullOrWhiteSpace(comment) ? "Attached " + name : comment, file);
            });

        private async Task<object?> AddCommentCoreAsync(HelpDeskActor actor, int ticketId, string comment, IFormFile? file)
        {
            if (string.IsNullOrWhiteSpace(comment))
            {
                throw new McpException("The comment is empty.");
            }

            if (comment.Length > NextGenLimits.MaxMessageChars)
            {
                throw new McpException(ScreenText.TooLong(comment.Length));
            }

            var ticket = await OwnTicketAsync(actor, ticketId);

            var task = new DTOTask
            {
                taskId = ticketId,
                ticketPassword = ticket.TicketPassword,
                sendEmails = true,
                colDTOTaskDetail = new System.Collections.Generic.List<DTOTaskDetail>
                {
                    new() { detailId = -1, detailType = DetailTypes.Visible, description = System.Net.WebUtility.HtmlEncode(comment), sendEmails = true, startTime = "", stopTime = "" },
                },
            };

            // The same method the ticket page uses, as a customer: the comment is always visible
            var result = await Task.Run(() => _upload.InsertUpdateTaskDetailMethod(_mcp.Connection, _mcp.BaseAddress, _mcp.ContentRoot, task, file!,
                actor.UserName, actor.UserId, false, false, actor.UserName, true));

            if (!result.isSuccess)
            {
                throw new McpException(result.message);
            }

            return new { ok = true, commentId = result.taskDetail.detailId };
        }

        [McpServerTool(Name = "get_my_profile", ReadOnly = true), Description("Your name, user name and email address.")]
        public Task<string> GetMyProfile() =>
            _mcp.RunAsync("get_my_profile", McpNeed.AnyUser, actor =>
                Task.FromResult<object?>(new { actor.UserName, actor.FirstName, actor.LastName, actor.Email }));

        [McpServerTool(Name = "update_my_profile"), Description("Change your first name, last name or email address. The password cannot be changed here.")]
        public Task<string> UpdateMyProfile(string? firstName = null, string? lastName = null, string? email = null) =>
            _mcp.RunAsync("update_my_profile", McpNeed.AnyUser, async actor =>
            {
                string newEmail = (email ?? actor.Email).Trim();

                if (!new EmailValidation().IsValidEmail(newEmail))
                {
                    throw new McpException("That is not a valid email address.");
                }

                await using var context = await _db.CreateDbContextAsync();

                if (await context.AdefHelpDeskUsers.AnyAsync(x => x.Email == newEmail && x.UserId != actor.UserId))
                {
                    throw new McpException("Another account already uses that email address.");
                }

                var user = await context.AdefHelpDeskUsers.FirstAsync(x => x.UserId == actor.UserId);
                user.FirstName = Cut((firstName ?? user.FirstName ?? "").Trim(), 50);
                user.LastName = Cut((lastName ?? user.LastName ?? "").Trim(), 50);
                user.Email = newEmail;
                await context.SaveChangesAsync();

                // Keep the sign-in account's email in step
                var identity = await _userManager.FindByNameAsync(actor.UserName);
                if (identity != null && !string.Equals(identity.Email, newEmail, StringComparison.OrdinalIgnoreCase))
                {
                    identity.Email = newEmail;
                    await _userManager.UpdateAsync(identity);
                }

                return new { ok = true, userName = user.Username, firstName = user.FirstName, lastName = user.LastName, email = user.Email };
            });

        private static string Cut(string value, int max) => value.Length <= max ? value : value.Substring(0, max);
    }
}
