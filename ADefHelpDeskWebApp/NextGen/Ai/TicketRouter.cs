#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    public sealed record RouteResult(int RoleId, string Reason, bool UsedCatchAll)
    {
        /// <summary>What the customer needs and what was tried, for the staff member who picks the ticket up.</summary>
        public string? StaffSummary { get; init; }
    }

    public interface ITicketRouter
    {
        Task<RouteResult> RouteAsync(int taskId, CancellationToken ct = default);
    }

    /// <summary>
    /// Picks a role from the plain-language descriptions. The AI must return a listed
    /// role id; anything else, or any error, uses the catch-all role.
    /// </summary>
    public sealed class TicketRouter : ITicketRouter
    {
        private readonly IAiClientProvider _clients;
        private readonly AiRoleService _roles;
        private readonly NextGenSettings _settings;
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly AiLogWriter _log;
        private readonly IConfiguration _config;

        public TicketRouter(IAiClientProvider clients, AiRoleService roles, NextGenSettings settings,
            IDbContextFactory<ADefHelpDeskContext> db, AiLogWriter log, IConfiguration config)
        {
            _clients = clients;
            _roles = roles;
            _settings = settings;
            _db = db;
            _log = log;
            _config = config;
        }

        private sealed class RouteJson
        {
            public int RoleId { get; set; }
            public string? Reason { get; set; }
            public string? Summary { get; set; }
        }

        public async Task<RouteResult> RouteAsync(int taskId, CancellationToken ct = default)
        {
            var roles = await _roles.GetAllAsync(ct);
            var catchAll = roles.Where(x => x.IsCatchAll).ToList() is { Count: 1 } one ? one[0] : null;
            int fallbackId = catchAll?.RoleId ?? 0;
            var options = await _settings.GetAsync(ct);

            RouteResult Fallback(string reason, string? summary = null) =>
                new(fallbackId, reason, true) { StaffSummary = summary };

            if (roles.Count == 0)
            {
                return Fallback("There are no roles to choose from.");
            }

            if (!options.Ai.IsComplete)
            {
                return Fallback("The AI connection is not set up, so the catch-all role was used.");
            }

            string ticket = await TicketTextAsync(taskId, options.AiName, ct);
            var (provider, model) = await _clients.DescribeAsync(ct);
            var watch = Stopwatch.StartNew();
            string outcome = "ok";
            long inputTokens = 0;
            long outputTokens = 0;

            try
            {
                var teams = new StringBuilder();
                foreach (var role in roles)
                {
                    teams.AppendLine($"- id {role.RoleId}: {role.RoleName}{(role.IsCatchAll ? " (catch-all)" : "")}. Handles: {(string.IsNullOrWhiteSpace(role.TicketDescription) ? "(no description)" : role.TicketDescription.ReplaceLineEndings(" "))}");
                }

                var messages = new List<ChatMessage>
                {
                    new(ChatRole.System, Prompts.Router(AppName())),
                    new(ChatRole.User, "Teams:\n" + teams + "\n" + AiJson.Quote("ticket", ticket)),
                };

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));

                var client = await _clients.GetAsync(ct);
                var result = await AiToolLoop.RunAsync(client, messages, Array.Empty<AIFunction>(), 1, 3000, null, timeout.Token);
                inputTokens = result.InputTokens;
                outputTokens = result.OutputTokens;

                var parsed = AiJson.Read<RouteJson>(result.Text);
                string? summary = string.IsNullOrWhiteSpace(parsed?.Summary) ? null : parsed!.Summary!.Trim();

                if (parsed == null || !roles.Any(x => x.RoleId == parsed.RoleId))
                {
                    outcome = "invalid role, catch-all used";
                    return Fallback("The AI did not choose a listed role, so the catch-all role was used.", summary);
                }

                string reason = string.IsNullOrWhiteSpace(parsed.Reason) ? "Chosen by the AI from the role descriptions." : parsed.Reason.Trim();
                return new RouteResult(parsed.RoleId, reason.Length > 1000 ? reason.Substring(0, 1000) : reason, parsed.RoleId == fallbackId) { StaffSummary = summary };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                outcome = "error: " + AiErrors.Describe(ex);
                return Fallback("The AI could not choose a role, so the catch-all role was used.");
            }
            finally
            {
                await _log.WriteAsync(taskId, new[]
                {
                    new AiLogEntry(taskId, "route", "", "", provider, model, (int)inputTokens, (int)outputTokens, watch.ElapsedMilliseconds, outcome, DateTime.UtcNow)
                }, CancellationToken.None);
            }
        }

        /// <summary>The ticket title and the customer-visible conversation, as plain text, cut to a sensible size.</summary>
        private async Task<string> TicketTextAsync(int taskId, string aiName, CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            var task = await context.AdefHelpDeskTasks.AsNoTracking().FirstOrDefaultAsync(x => x.TaskId == taskId, ct);
            var details = await context.AdefHelpDeskTaskDetails.AsNoTracking()
                .Where(x => x.TaskId == taskId && x.DetailType == "Comment - Visible").OrderBy(x => x.DetailId).ToListAsync(ct);
            var authors = await context.AdefHelpDeskAiTicketDetail.AsNoTracking()
                .Where(x => details.Select(d => d.DetailId).Contains(x.DetailId)).ToDictionaryAsync(x => x.DetailId, x => x.Author, ct);

            var text = new StringBuilder();
            text.AppendLine("Title: " + (task?.Description ?? ""));

            foreach (var detail in details)
            {
                authors.TryGetValue(detail.DetailId, out byte author);
                string who = author == (byte)MessageAuthor.Ai ? aiName : author == (byte)MessageAuthor.Staff ? "Staff" : "Customer";
                text.AppendLine($"{who}: {PlainText.FromHtml(detail.Description)}");
            }

            string all = text.ToString();
            return all.Length > 8000 ? all.Substring(0, 8000) + "\n[cut]" : all;
        }

        private string AppName()
        {
            try
            {
                string name = new GeneralSettings(_config.GetConnectionString("DefaultConnection")).ApplicationName;
                return string.IsNullOrWhiteSpace(name) ? "the help desk" : name;
            }
            catch (Exception)
            {
                return "the help desk";
            }
        }
    }

    public static class PlainText
    {
        /// <summary>Stored comments are HTML. The AI gets them as plain text.</summary>
        public static string FromHtml(string? html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return "";
            }

            string text = System.Text.RegularExpressions.Regex.Replace(html, @"<\s*(br|/p|/div|/li|/h[1-6])\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "");
            text = System.Net.WebUtility.HtmlDecode(text);
            return System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        }
    }
}
