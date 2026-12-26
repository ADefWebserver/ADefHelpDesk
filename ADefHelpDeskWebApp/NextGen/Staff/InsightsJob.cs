#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Staff
{
    /// <summary>
    /// "Improve on our processes": once a week the AI looks at the last 30 days of
    /// escalated tickets and proposes missing pages, weak pages and process notes.
    /// It writes proposals only; staff decide. A SQL lock and the saved time of the
    /// last run make sure it runs once, however many servers there are.
    /// </summary>
    public sealed class InsightsJob
    {
        private const string LockName = "ADefHelpDesk-Insights";

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly IAiClientProvider _clients;
        private readonly IKnowledgeStore _kb;
        private readonly ILogStore _logStore;
        private readonly IConfiguration _config;

        public InsightsJob(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, IAiClientProvider clients,
            IKnowledgeStore kb, ILogStore logStore, IConfiguration config)
        {
            _db = db;
            _settings = settings;
            _clients = clients;
            _kb = kb;
            _logStore = logStore;
            _config = config;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        private sealed class InsightsJson
        {
            public List<ProposalJson>? Proposals { get; set; }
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

        /// <summary>Runs when insights are on and the last run was 7 or more days ago. Returns the number of proposals written, or -1 when it did not run.</summary>
        public async Task<int> RunIfDueAsync(CancellationToken ct = default, bool force = false)
        {
            _settings.Refresh();
            var options = await _settings.GetAsync(ct);

            if (!options.Enabled || !options.InsightsEnabled || !options.KnowledgebaseEnabled || !options.Ai.IsComplete)
            {
                return -1;
            }

            if (!force && options.LastInsightsUtc.HasValue && DateTime.UtcNow - options.LastInsightsUtc.Value < TimeSpan.FromDays(7))
            {
                return -1;
            }

            // One server at a time; the others skip
            await using var lockConnection = new SqlConnection(Connection);
            await lockConnection.OpenAsync(ct);
            await using (var cmd = new SqlCommand(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r", lockConnection))
            {
                cmd.Parameters.AddWithValue("@name", LockName);
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) < 0)
                {
                    return -1;
                }
            }

            // Another server may have just finished: read the time again inside the lock
            _settings.Refresh();
            options = await _settings.GetAsync(ct);
            if (!force && options.LastInsightsUtc.HasValue && DateTime.UtcNow - options.LastInsightsUtc.Value < TimeSpan.FromDays(7))
            {
                return -1;
            }

            // The run is recorded before the work, so a failing run is not repeated every hour
            await _settings.SetAsync(NextGenSettings.LastInsightsUtc, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), ct);

            string tickets = await EscalatedTicketsAsync(ct);
            if (tickets.Length == 0)
            {
                return 0;
            }

            var pending = await _kb.ListProposalsAsync(HelpDeskActor.Worker, KbProposalState.Pending, ct);
            string pendingList = pending.Count == 0 ? "(none)" : string.Join("\n", pending.Select(x => $"- {x.Path}: {x.Title}"));
            var pages = await _kb.ListAsync(KbReader.Staff, ct);
            string pageList = pages.Count == 0 ? "(none yet)" : string.Join("\n", pages.Take(300).Select(x => $"- {x.Path}: {x.Title}"));

            var tools = new List<AIFunction>
            {
                AIFunctionFactory.Create(async (string path) =>
                    (await _kb.ReadAsync(KbReader.Staff, path, ct)) is { } page ? AiJson.Quote("page", page.Markdown) : "Not found.",
                    "kb_read", "Read one existing help page by its path."),
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));

            var client = await _clients.GetAsync(ct);
            var result = await AiToolLoop.RunAsync(client, new List<ChatMessage>
            {
                new(ChatRole.System, Prompts.Insights(AppName())),
                new(ChatRole.User, $"Existing help pages:\n{pageList}\n\nProposals already pending (skip these topics):\n{pendingList}\n\n{AiJson.Quote("tickets", tickets)}"),
            }, tools, 6, 16000, null, timeout.Token);

            var parsed = AiJson.Read<InsightsJson>(result.Text);
            int written = 0;

            foreach (var proposal in (parsed?.Proposals ?? new List<ProposalJson>()).Take(8))
            {
                if (string.IsNullOrWhiteSpace(proposal.Markdown) || string.IsNullOrWhiteSpace(proposal.Title))
                {
                    continue;
                }

                string path = KnowledgeStore.NormalizePath(string.IsNullOrWhiteSpace(proposal.Path) ? "Insights/" + proposal.Title : proposal.Path);

                // Topics already pending are skipped, by path or by title
                if (pending.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Title, proposal.Title.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string kind = proposal.Kind switch
                {
                    KbProposalKind.EditPage => KbProposalKind.EditPage,
                    KbProposalKind.ProcessNote => KbProposalKind.ProcessNote,
                    _ => KbProposalKind.NewPage,
                };

                await _kb.ProposeAsync(HelpDeskActor.Worker, new KbProposalDraft(kind, null, path, proposal.Title.Trim(),
                    kind == KbProposalKind.ProcessNote ? KbAudience.Internal : (proposal.Audience ?? KbAudience.Customer),
                    proposal.Markdown, "Weekly insights: " + (proposal.Reason ?? ""), null), ct);
                written++;
            }

            return written;
        }

        /// <summary>Up to 60 tickets of the last 30 days that ended with staff: title, first message and what the AI searched for.</summary>
        private async Task<string> EscalatedTicketsAsync(CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            DateTime since = DateTime.Now.AddDays(-30);

            var rows = await (from ai in context.AdefHelpDeskAiTicket.AsNoTracking()
                              join task in context.AdefHelpDeskTasks.AsNoTracking() on ai.TaskId equals task.TaskId
                              where ai.State == AiTicketState.Escalated && task.CreatedDate >= since
                              orderby task.TaskId descending
                              select new { task.TaskId, task.Description, ai.RoutingReason }).Take(60).ToListAsync(ct);

            var text = new StringBuilder();

            foreach (var row in rows)
            {
                string? first = await (from detail in context.AdefHelpDeskTaskDetails.AsNoTracking()
                                       where detail.TaskId == row.TaskId && detail.DetailType == DetailTypes.Visible
                                       orderby detail.DetailId
                                       select detail.Description).FirstOrDefaultAsync(ct);

                string searches = "";
                try
                {
                    var log = await _logStore.ReadAiAsync(row.TaskId, 50, null, ct);
                    searches = string.Join("; ", log.Rows.Where(x => x.Step == "kb_search").Select(x => $"\"{x.Query}\" found {(x.Pages.Length == 0 ? "nothing" : x.Pages)}"));
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    searches = "";
                }

                string question = PlainText.FromHtml(first);
                text.AppendLine($"Ticket: {row.Description}");
                text.AppendLine($"Question: {(question.Length > 800 ? question.Substring(0, 800) + "..." : question)}");
                if (searches.Length > 0)
                {
                    text.AppendLine($"AI searches: {searches}");
                }
                text.AppendLine();
            }

            return text.ToString();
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
}
