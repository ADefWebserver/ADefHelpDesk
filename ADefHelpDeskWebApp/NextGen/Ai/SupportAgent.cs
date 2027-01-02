#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Ai
{
    public enum MessageAuthor : byte { Customer = 1, Ai = 2, Staff = 3 }
    public enum MessageThread : byte { Customer = 1, Staff = 2 }

    public sealed record ChatTurn(MessageAuthor Author, string Text);
    public sealed record AgentRequest(HelpDeskActor Actor, int TaskId, IReadOnlyList<ChatTurn> Turns, string? ScreenHelpOrigin);
    public sealed record AgentReply(string AnswerMarkdown, bool Answered, IReadOnlyList<string> SourcePaths, string? SuggestedNextStep, bool IsEnglish);
    public sealed record KbSource(string Path, string Title);

    public interface ISupportAgent
    {
        Task<AgentReply> AnswerAsync(AgentRequest request, CancellationToken ct = default);
    }

    /// <summary>Page tools the AI may use once the customer has allowed screen help. Supplied by the screen help service.</summary>
    public interface IPageToolSource
    {
        Task<IReadOnlyList<AIFunction>> ToolsAsync(HelpDeskActor actor, int taskId, string siteOrigin, CancellationToken ct = default);
    }

    /// <summary>
    /// One AI answer for a customer. The AI has read-only tools and sees only pages
    /// marked Customer (the store enforces that). It cannot send, delete or change anything.
    /// </summary>
    public sealed class SupportAgent : ISupportAgent
    {
        public const int MaxToolRounds = 6;

        /// <summary>With screen help on, one request can need: search, read, outline, move, outline, fill, highlight.</summary>
        public const int MaxToolRoundsWithScreenHelp = 10;
        public const int MaxSeconds = 90;
        public const int MaxPageChars = 20000;
        /// <summary>
        /// The answer itself is asked to stay short (about 1,500 tokens). The limit sent to
        /// the provider is higher, because thinking models spend output tokens on reasoning too.
        /// </summary>
        public const int MaxOutputTokens = 6000;

        private readonly IAiClientProvider _clients;
        private readonly IKnowledgeStore _kb;
        private readonly NextGenSettings _settings;
        private readonly AiLogWriter _log;
        private readonly IConfiguration _config;
        private readonly IPageToolSource? _pageTools;

        public SupportAgent(IAiClientProvider clients, IKnowledgeStore kb, NextGenSettings settings, AiLogWriter log,
            IConfiguration config, IPageToolSource? pageTools = null)
        {
            _clients = clients;
            _kb = kb;
            _settings = settings;
            _log = log;
            _config = config;
            _pageTools = pageTools;
        }

        private sealed class ReplyJson
        {
            public string? AnswerMarkdown { get; set; }
            public bool Answered { get; set; }
            public List<string>? SourcePaths { get; set; }
            public string? SuggestedNextStep { get; set; }
            public bool? IsEnglish { get; set; }
        }

        private sealed class PageResultJson
        {
            public bool Ok { get; set; }
        }

        /// <summary>
        /// True when the AI did something on the customer's page in this answer. Looking at it
        /// (page_outline) does not count. The result is read, because a page that refuses is not
        /// an error for the tool loop. It comes bare from the help desk's own page and inside
        /// page_result tags from another site.
        /// </summary>
        internal static bool UsedPage(IEnumerable<AiToolCall> calls) =>
            calls.Any(x => !x.Failed && x.Name.StartsWith("page_", StringComparison.Ordinal) && x.Name != "page_outline"
                && AiJson.Read<PageResultJson>(x.Result)?.Ok == true);

        public async Task<AgentReply> AnswerAsync(AgentRequest request, CancellationToken ct = default)
        {
            var options = await _settings.GetAsync(ct);
            var (provider, model) = await _clients.DescribeAsync(ct);
            string appName = ApplicationName();

            var entries = new List<AiLogEntry>();
            var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tools = new List<AIFunction>();

            if (options.KnowledgebaseEnabled)
            {
                tools.Add(AIFunctionFactory.Create(async (string query, int top = 8) =>
                {
                    var hits = await _kb.SearchAsync(KbReader.Customer, query, Math.Clamp(top, 1, 8), ct);
                    return JsonSerializer.Serialize(hits.Select(x => new { path = x.Path, title = x.Title, snippet = x.Snippet }));
                }, "kb_search", "Search the help pages by keywords. Returns the path, title and a snippet of each matching page. Try different words if nothing is found."));

                tools.Add(AIFunctionFactory.Create(async (string path) =>
                {
                    var page = await _kb.ReadAsync(KbReader.Customer, path, ct);
                    if (page == null)
                    {
                        return "Not found: there is no help page with that path.";
                    }

                    read.Add(page.Path);
                    string text = page.Markdown.Length > MaxPageChars ? page.Markdown.Substring(0, MaxPageChars) + "\n[The page continues. It was cut here.]" : page.Markdown;
                    return AiJson.Quote("page", $"path: {page.Path}\ntitle: {page.Title}\n\n{text}");
                }, "kb_read", "Read one help page by its path, as returned by kb_search."));
            }

            bool screenHelp = false;
            if (_pageTools != null && !string.IsNullOrEmpty(request.ScreenHelpOrigin))
            {
                var pageTools = await _pageTools.ToolsAsync(request.Actor, request.TaskId, request.ScreenHelpOrigin, ct);
                tools.AddRange(pageTools);
                screenHelp = pageTools.Count > 0;
            }

            var messages = new List<ChatMessage> { new(ChatRole.System, Prompts.SupportAgent(options.AiName, appName, options.KnowledgebaseEnabled, screenHelp ? request.ScreenHelpOrigin : null)) };

            foreach (var turn in request.Turns)
            {
                switch (turn.Author)
                {
                    case MessageAuthor.Ai:
                        messages.Add(new ChatMessage(ChatRole.Assistant, turn.Text));
                        break;
                    case MessageAuthor.Staff:
                        messages.Add(new ChatMessage(ChatRole.User, AiJson.Quote("staff_message", turn.Text)));
                        break;
                    default:
                        messages.Add(new ChatMessage(ChatRole.User, AiJson.Quote("customer_message", turn.Text)));
                        break;
                }
            }

            var calls = new List<AiToolCall>();
            var watch = Stopwatch.StartNew();
            long loggedInput = 0;
            long loggedOutput = 0;

            Task OnToolCall(AiToolCall call)
            {
                calls.Add(call);
                loggedInput += call.InputTokens;
                loggedOutput += call.OutputTokens;

                string query = call.Arguments.TryGetValue("query", out var q) ? q?.ToString() ?? ""
                    : call.Arguments.TryGetValue("path", out var p) ? p?.ToString() ?? "" : "";

                string pages = "";
                if (call.Name == "kb_search" && !call.Failed)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(call.Result);
                        pages = string.Join(";", doc.RootElement.EnumerateArray().Select(x => x.GetProperty("path").GetString()));
                    }
                    catch (Exception)
                    {
                        pages = "";
                    }
                }
                else if (call.Name == "kb_read")
                {
                    pages = call.Result.StartsWith("Not found", StringComparison.Ordinal) ? "" : query;
                }

                entries.Add(new AiLogEntry(request.TaskId, call.Name, query, pages, provider, model,
                    (int)call.InputTokens, (int)call.OutputTokens, call.DurationMs,
                    call.Failed ? "error" : (call.Name == "kb_read" && pages == "" ? "not_found" : "ok"), DateTime.UtcNow));

                return Task.CompletedTask;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(MaxSeconds));

                var client = await _clients.GetAsync(ct);
                var result = await AiToolLoop.RunAsync(client, messages, tools, screenHelp ? MaxToolRoundsWithScreenHelp : MaxToolRounds, MaxOutputTokens, OnToolCall, timeout.Token);

                var parsed = AiJson.Read<ReplyJson>(result.Text);
                string answer = (parsed?.AnswerMarkdown ?? "").Trim();
                bool answered = parsed?.Answered ?? false;
                bool isEnglish = parsed?.IsEnglish ?? true;

                if (parsed == null || answer.Length == 0)
                {
                    // The model did not answer in the asked shape: keep its words, but do not count it as an answer from the pages
                    answer = (result.Text ?? "").Trim();
                    answered = false;

                    if (answer.Length == 0)
                    {
                        throw new InvalidOperationException("The AI returned an empty answer.");
                    }
                }

                // Sources the AI did not actually read in this answer are removed
                var sources = (parsed?.SourcePaths ?? new List<string>())
                    .Select(KnowledgeStore.NormalizePath)
                    .Where(x => read.Contains(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Something done on the customer's page needs no help page behind it
                if (answered && sources.Count == 0 && !UsedPage(calls))
                {
                    answered = false;
                    answer += "\n\n*I could not find this in our help pages, so I can't be sure it is right. You can send this to the team to check.*";
                }

                if (!answered)
                {
                    sources.Clear();
                }

                entries.Add(new AiLogEntry(request.TaskId, "answer", "", string.Join(";", sources), provider, model,
                    (int)Math.Max(0, result.InputTokens - loggedInput), (int)Math.Max(0, result.OutputTokens - loggedOutput),
                    watch.ElapsedMilliseconds, !isEnglish ? "not_english" : (answered ? "answered" : "not_answered"), DateTime.UtcNow));

                return new AgentReply(answer, answered, sources, parsed?.SuggestedNextStep, isEnglish);
            }
            catch (Exception ex)
            {
                bool timedOut = ex is OperationCanceledException && !ct.IsCancellationRequested;
                entries.Add(new AiLogEntry(request.TaskId, "answer", "", "", provider, model, 0, 0, watch.ElapsedMilliseconds,
                    timedOut ? "error: no answer within 90 seconds" : "error: " + AiErrors.Describe(ex), DateTime.UtcNow));

                if (timedOut)
                {
                    throw new TimeoutException("The AI did not answer within 90 seconds.", ex);
                }

                throw;
            }
            finally
            {
                await _log.WriteAsync(request.TaskId, entries, CancellationToken.None);
            }
        }

        private string ApplicationName()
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
}
