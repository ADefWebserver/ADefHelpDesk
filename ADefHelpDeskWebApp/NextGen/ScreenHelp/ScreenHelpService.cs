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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.ScreenHelp
{
    public sealed record HelpSite(string Origin, string Title, string PagePath, bool IsHelpDesk);
    /// <summary>The pairing code is given for other sites only. It is shown once and stored as a hash.</summary>
    public sealed record ScreenGrant(bool Ok, DateTime? UntilUtc, string? PairingCode, string? Message, int SessionId = 0);
    public sealed record ScreenSessionInfo(int SessionId, string SiteOrigin, bool IsHelpDesk, DateTime UntilUtc, bool Connected);

    public interface IScreenHelpService
    {
        /// <summary>The sites the AI may help on: customer pages in the knowledgebase that hold a site address.</summary>
        Task<IReadOnlyList<HelpSite>> ListSitesAsync(CancellationToken ct = default);
        Task<ScreenGrant> GrantAsync(HelpDeskActor actor, int taskId, string siteOrigin, string clientIp, string userAgent, string textVersion, CancellationToken ct = default);
        Task RevokeAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default);

        /// <summary>Withdraws one approval whose start was called off. A newer approval for the same conversation stays.</summary>
        Task WithdrawAsync(HelpDeskActor actor, int taskId, int sessionId, CancellationToken ct = default);
        Task<string> InvokeAsync(HelpDeskActor actor, int taskId, string tool, string argumentsJson, CancellationToken ct = default);
        Task<ScreenSessionInfo?> ActiveAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default);
    }

    /// <summary>
    /// Connects the AI's page tools to the customer's own browser tab on the help desk.
    /// The chat panel registers itself here while screen help is allowed.
    /// </summary>
    public sealed class PageToolHub
    {
        private readonly ConcurrentDictionary<int, Func<string, string, Task<string>>> _pages = new();

        public void Register(int taskId, Func<string, string, Task<string>> run) => _pages[taskId] = run;

        public void Unregister(int taskId, Func<string, string, Task<string>> run)
        {
            if (_pages.TryGetValue(taskId, out var current) && ReferenceEquals(current, run))
            {
                _pages.TryRemove(taskId, out _);
            }
        }

        public Func<string, string, Task<string>>? Find(int taskId) => _pages.TryGetValue(taskId, out var run) ? run : null;
    }

    /// <summary>
    /// Screen help: with the customer's recorded consent, the AI may point at and operate
    /// a page, only on a site that is listed in the knowledgebase. A grant covers one
    /// conversation on one site for 30 minutes. No stored consent record, no access.
    /// The site must still be listed on every single command.
    /// </summary>
    public sealed class ScreenHelpService : IScreenHelpService, IPageToolSource
    {
        public static readonly TimeSpan GrantLength = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan CodeLength = TimeSpan.FromMinutes(2);
        public static readonly string[] Tools = { "page_outline", "page_highlight", "page_navigate", "page_fill", "page_click" };

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly NextGenSettings _settings;
        private readonly IKnowledgeStore _kb;
        private readonly ILogStore _logs;
        private readonly PageToolHub _hub;
        private readonly IConfiguration _config;

        public ScreenHelpService(IDbContextFactory<ADefHelpDeskContext> db, NextGenSettings settings, IKnowledgeStore kb, ILogStore logs, PageToolHub hub, IConfiguration config)
        {
            _db = db;
            _settings = settings;
            _kb = kb;
            _logs = logs;
            _hub = hub;
            _config = config;
        }

        public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

        public static string NewSecret() =>
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string? Origin(string? value)
        {
            try
            {
                return KnowledgeStore.NormalizeOrigin(value);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        // ---- Listed sites -----------------------------------------------------

        public async Task<IReadOnlyList<HelpSite>> ListSitesAsync(CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);

            if (!options.ScreenHelpEnabled)
            {
                return Array.Empty<HelpSite>();
            }

            string? helpDesk = NextGenSettings.IsValidPublicBaseUrl(options.PublicBaseUrl)
                ? Origin(new Uri(options.PublicBaseUrl).GetLeftPart(UriPartial.Authority))
                : null;

            // Only pages customers can read count: the store's Customer view leaves out internal and deleted pages
            return (await _kb.ListAsync(KbReader.Customer, ct))
                .Where(x => !string.IsNullOrEmpty(x.ScreenHelpOrigin))
                .GroupBy(x => x.ScreenHelpOrigin!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new HelpSite(g.Key, g.First().Title, g.First().Path, string.Equals(g.Key, helpDesk, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.IsHelpDesk).ThenBy(x => x.Origin)
                .ToList();
        }

        private async Task<HelpSite?> ListedAsync(string? origin, CancellationToken ct)
        {
            string? wanted = Origin(origin);
            return wanted == null ? null : (await ListSitesAsync(ct)).FirstOrDefault(x => string.Equals(x.Origin, wanted, StringComparison.OrdinalIgnoreCase));
        }

        // ---- Grant and revoke -------------------------------------------------

        public async Task<ScreenGrant> GrantAsync(HelpDeskActor actor, int taskId, string siteOrigin, string clientIp, string userAgent, string textVersion, CancellationToken ct = default)
        {
            var site = await ListedAsync(siteOrigin, ct);

            if (site == null)
            {
                return new ScreenGrant(false, null, null, "No permission was given: that site is not one the assistant can help on.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);

            // The conversation must be the customer's own, and still with the AI
            bool owned = actor.UserId > 0 && await (from task in context.AdefHelpDeskTasks
                                                     join ai in context.AdefHelpDeskAiTicket on task.TaskId equals ai.TaskId
                                                     where task.TaskId == taskId && task.RequesterUserId == actor.UserId && ai.State == AiTicketState.Chatting
                                                     select task.TaskId).AnyAsync(ct);

            if (!owned)
            {
                return new ScreenGrant(false, null, null, "No permission was given: this conversation is not open.");
            }

            DateTime now = DateTime.UtcNow;
            DateTime until = now.Add(GrantLength);

            // The consent record comes first. If it cannot be written, there is no access.
            try
            {
                await _logs.WriteConsentAsync(new ConsentRecord(actor.UserId, taskId, site.Origin, actor.UserName,
                    string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp, userAgent ?? "", textVersion, true, now, until), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                return new ScreenGrant(false, null, null, "No permission was given: your approval could not be recorded. Please try again later.");
            }

            await EndSessionsAsync(context, taskId, ct);

            string? code = site.IsHelpDesk ? null : NewSecret();

            var session = new AdefHelpDeskAiScreenSession
            {
                TaskId = taskId,
                UserId = actor.UserId,
                SiteOrigin = site.Origin,
                CodeHash = code == null ? null : Hash(code),
                CodeExpiresUtc = code == null ? null : now.Add(CodeLength),
                UntilUtc = until,
            };

            context.AdefHelpDeskAiScreenSession.Add(session);
            await context.SaveChangesAsync(ct);
            Log.InsertLog(_config.GetConnectionString("DefaultConnection"), taskId, actor.UserId, $"{actor.UserName} allowed the assistant to help on {site.Origin} for 30 minutes.");
            return new ScreenGrant(true, until, code, null, session.SessionId);
        }

        private static Task EndSessionsAsync(ADefHelpDeskContext context, int taskId, CancellationToken ct) =>
            context.Database.ExecuteSqlRawAsync(
                @"DELETE c FROM ADefHelpDesk_AiScreenCommand c INNER JOIN ADefHelpDesk_AiScreenSession s ON s.SessionID = c.SessionID WHERE s.TaskID = {0} AND s.EndedUtc IS NULL;
                  UPDATE ADefHelpDesk_AiScreenSession SET EndedUtc = SYSUTCDATETIME() WHERE TaskID = {0} AND EndedUtc IS NULL",
                new object[] { taskId }, ct);

        internal static Task EndSessionAsync(ADefHelpDeskContext context, int sessionId, CancellationToken ct) =>
            context.Database.ExecuteSqlRawAsync(
                @"DELETE FROM ADefHelpDesk_AiScreenCommand WHERE SessionID = {0};
                  UPDATE ADefHelpDesk_AiScreenSession SET EndedUtc = SYSUTCDATETIME() WHERE SessionID = {0} AND EndedUtc IS NULL",
                new object[] { sessionId }, ct);

        public async Task RevokeAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);

            if (!await context.AdefHelpDeskTasks.AnyAsync(x => x.TaskId == taskId && x.RequesterUserId == actor.UserId && actor.UserId > 0, ct))
            {
                return;
            }

            await EndSessionsAsync(context, taskId, ct);
            Log.InsertLog(_config.GetConnectionString("DefaultConnection"), taskId, actor.UserId, $"{actor.UserName} stopped the assistant's help on the page.");
        }

        public async Task WithdrawAsync(HelpDeskActor actor, int taskId, int sessionId, CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);

            if (actor.UserId > 0 && await context.AdefHelpDeskAiScreenSession.AnyAsync(x => x.SessionId == sessionId && x.TaskId == taskId && x.UserId == actor.UserId && x.EndedUtc == null, ct))
            {
                await EndSessionAsync(context, sessionId, ct);
                Log.InsertLog(_config.GetConnectionString("DefaultConnection"), taskId, actor.UserId, $"The help on the page for {actor.UserName} was called off before it started.");
            }
        }

        /// <summary>
        /// The running session of a conversation, or null. A session whose site is no
        /// longer listed is ended here, so taking a site off its page stops it at once.
        /// </summary>
        private async Task<(AdefHelpDeskAiScreenSession Session, HelpSite Site)?> RunningAsync(int taskId, int userId, CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            DateTime now = DateTime.UtcNow;

            var session = await context.AdefHelpDeskAiScreenSession.AsNoTracking()
                .FirstOrDefaultAsync(x => x.TaskId == taskId && x.UserId == userId && x.EndedUtc == null, ct);

            if (session == null)
            {
                return null;
            }

            var site = session.UntilUtc > now ? await ListedAsync(session.SiteOrigin, ct) : null;

            if (site == null)
            {
                await EndSessionAsync(context, session.SessionId, ct);
                return null;
            }

            return (session, site);
        }

        public async Task<ScreenSessionInfo?> ActiveAsync(HelpDeskActor actor, int taskId, CancellationToken ct = default)
        {
            var running = await RunningAsync(taskId, actor.UserId, ct);
            return running == null ? null
                : new ScreenSessionInfo(running.Value.Session.SessionId, running.Value.Site.Origin, running.Value.Site.IsHelpDesk,
                    running.Value.Session.UntilUtc, running.Value.Site.IsHelpDesk || running.Value.Session.TokenHash != null);
        }

        // ---- Commands ---------------------------------------------------------

        public async Task<string> InvokeAsync(HelpDeskActor actor, int taskId, string tool, string argumentsJson, CancellationToken ct = default)
        {
            if (Array.IndexOf(Tools, tool) < 0)
            {
                return Error("There is no such page tool.");
            }

            // The session and the listing are checked on every command
            var running = await RunningAsync(taskId, actor.UserId, ct);

            if (running == null)
            {
                return Error("The customer has not allowed help on a page, or the permission has ended. Explain the steps in words.");
            }

            var (session, site) = running.Value;

            if (site.IsHelpDesk)
            {
                var page = _hub.Find(taskId);

                if (page == null)
                {
                    return Error("The customer's page is not connected right now. Explain the steps in words.");
                }

                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    return await page(tool, argumentsJson).WaitAsync(timeout.Token);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    return Error("The page did not answer. Explain the steps in words.");
                }
            }

            // Another listed site: the command goes through SQL, so the site and the chat may be on different servers
            if (session.TokenHash == null)
            {
                return Error(ScreenText.SiteNotReady(site.Origin));
            }

            long commandId;
            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var command = new AdefHelpDeskAiScreenCommand
                {
                    SessionId = session.SessionId,
                    Tool = tool,
                    ArgumentsJson = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson,
                    CreatedUtc = DateTime.UtcNow,
                };
                context.AdefHelpDeskAiScreenCommand.Add(command);
                await context.SaveChangesAsync(ct);
                commandId = command.CommandId;
            }

            DateTime giveUp = DateTime.UtcNow.AddSeconds(25);

            while (DateTime.UtcNow < giveUp)
            {
                await Task.Delay(400, ct);
                await using var context = await _db.CreateDbContextAsync(ct);
                string? result = await context.AdefHelpDeskAiScreenCommand.AsNoTracking()
                    .Where(x => x.CommandId == commandId && x.CompletedUtc != null).Select(x => x.ResultJson).FirstOrDefaultAsync(ct);

                if (result != null)
                {
                    // What a site's page says is untrusted data, like customer text
                    return AiJson.Quote("page_result", result.Length > 20000 ? result.Substring(0, 20000) : result);
                }
            }

            return Error("The page on " + site.Origin + " did not answer. Explain the steps in words.");
        }

        // Plain text for the model: apostrophes are not escaped
        private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message }, Readable);

        // ---- Tools for the AI -------------------------------------------------

        public async Task<IReadOnlyList<AIFunction>> ToolsAsync(HelpDeskActor actor, int taskId, string siteOrigin, CancellationToken ct = default)
        {
            if (await RunningAsync(taskId, actor.UserId, ct) == null)
            {
                return Array.Empty<AIFunction>();
            }

            Task<string> Run(string tool, object arguments) => InvokeAsync(actor, taskId, tool, JsonSerializer.Serialize(arguments), ct);

            return new List<AIFunction>
            {
                AIFunctionFactory.Create(() => Run("page_outline", new { }),
                    "page_outline", "Shows the headings and the marked controls (with their ids) of the page the customer is looking at. Never returns what the customer typed."),
                AIFunctionFactory.Create((string id, string message) => Run("page_highlight", new { id, message }),
                    "page_highlight", "Highlights one marked control on the customer's page and shows a short message next to it. Visual only."),
                AIFunctionFactory.Create((string page) => Run("page_navigate", new { page }),
                    "page_navigate", "Moves the customer to another page. On the help desk: home, my-tickets, profile, or ticket:<number> for one of their tickets. On another site: the id of a marked link."),
                AIFunctionFactory.Create((string id, string value) => Run("page_fill", new { id, value }),
                    "page_fill", "Types a value into one marked field on the customer's page. Never passwords."),
                AIFunctionFactory.Create((string id) => Run("page_click", new { id }),
                    "page_click", "Clicks one marked button on the customer's page. Buttons that submit, save or delete are never marked."),
            };
        }
    }
}
