#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    /// <summary>What the settings page shows. It never contains the AI key, only whether one is set.</summary>
    public sealed class NextGenSettingsModel
    {
        public bool Enabled { get; set; }
        public string AiName { get; set; } = "AI Assistant";
        public bool AnswerNewTickets { get; set; } = true;
        public string SuggestOnComments { get; set; } = "Off";
        public bool KnowledgebaseEnabled { get; set; } = true;
        public string PublicBaseUrl { get; set; } = "";
        public int IdleCloseHours { get; set; } = 24;
        public int DailyTurnsPerCustomer { get; set; } = 40;
        public bool InsightsEnabled { get; set; }
        public string AiProvider { get; set; } = "";
        public string AiModel { get; set; } = "";
        public string AiEndpoint { get; set; } = "";
        /// <summary>Write-only. Empty means "keep the key that is saved".</summary>
        public string NewAiApiKey { get; set; } = "";
        public bool AiKeyIsSet { get; set; }
        public bool AiKeyFromConfiguration { get; set; }
        public bool AiTested { get; set; }
        public bool McpCustomerEnabled { get; set; }
        public bool McpAdminEnabled { get; set; }
        public bool ScreenHelpEnabled { get; set; }
        public bool WebMcpEnabled { get; set; }
    }

    public sealed record AdminResult(bool Ok, string Message, IReadOnlyList<ReadinessItem>? Readiness = null);

    /// <summary>
    /// Reads and saves the Next Generation settings for superusers. Every rule is
    /// enforced here, on the server: the mode cannot be turned on with a failing check,
    /// and the AI key is never returned.
    /// </summary>
    public sealed class NextGenAdminService
    {
        private readonly NextGenSettings _settings;
        private readonly NextGenReadiness _readiness;
        private readonly IAiClientProvider _clients;
        private readonly IKnowledgeStore _kb;
        private readonly IConfiguration _config;
        private readonly AiModelCatalog _models;

        public NextGenAdminService(NextGenSettings settings, NextGenReadiness readiness, IAiClientProvider clients, IKnowledgeStore kb, IConfiguration config, AiModelCatalog models)
        {
            _settings = settings;
            _readiness = readiness;
            _clients = clients;
            _kb = kb;
            _config = config;
            _models = models;
        }

        private static void RequireSuperUser(HelpDeskActor actor)
        {
            if (!actor.IsSuperUser)
            {
                throw new UnauthorizedAccessException("Must be a Super Administrator.");
            }
        }

        public async Task<NextGenSettingsModel> GetAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            RequireSuperUser(actor);
            _settings.Refresh();
            var o = await _settings.GetAsync(ct);

            return new NextGenSettingsModel
            {
                Enabled = o.Enabled,
                AiName = o.AiName,
                AnswerNewTickets = o.AnswerNewTickets,
                SuggestOnComments = o.SuggestOnComments.ToString(),
                KnowledgebaseEnabled = o.KnowledgebaseEnabled,
                PublicBaseUrl = o.PublicBaseUrl,
                IdleCloseHours = o.IdleCloseHours,
                DailyTurnsPerCustomer = o.DailyTurnsPerCustomer,
                InsightsEnabled = o.InsightsEnabled,
                AiProvider = o.Ai.Provider,
                AiModel = o.Ai.Model,
                AiEndpoint = o.Ai.Endpoint,
                NewAiApiKey = "",
                AiKeyIsSet = !string.IsNullOrEmpty(o.Ai.ApiKey),
                AiKeyFromConfiguration = o.AiKeyFromConfiguration,
                AiTested = o.AiTested,
                McpCustomerEnabled = o.McpCustomerEnabled,
                McpAdminEnabled = o.McpAdminEnabled,
                ScreenHelpEnabled = o.ScreenHelpEnabled,
                WebMcpEnabled = o.WebMcpEnabled,
            };
        }

        public Task<IReadOnlyList<ReadinessItem>> CheckAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            RequireSuperUser(actor);
            return _readiness.CheckAsync(ct);
        }

        /// <summary>Saves everything except the main switch, which is saved last and only if every check passes.</summary>
        public async Task<AdminResult> SaveAsync(HelpDeskActor actor, NextGenSettingsModel model, CancellationToken ct = default)
        {
            RequireSuperUser(actor);

            string aiName = (model.AiName ?? "").Trim();
            if (aiName.Length < 1 || aiName.Length > 50)
            {
                return new AdminResult(false, "The AI's name must be 1 to 50 characters.");
            }

            string baseUrl = (model.PublicBaseUrl ?? "").Trim().TrimEnd('/');
            if (baseUrl.Length > 0 && !NextGenSettings.IsValidPublicBaseUrl(baseUrl))
            {
                return new AdminResult(false, "The site address must be an https address, such as https://help.example.com (http is allowed for localhost only).");
            }

            if (model.IdleCloseHours < 1 || model.IdleCloseHours > 720)
            {
                return new AdminResult(false, "Idle hours must be between 1 and 720.");
            }

            if (model.DailyTurnsPerCustomer < 1 || model.DailyTurnsPerCustomer > 1000)
            {
                return new AdminResult(false, "The daily limit must be between 1 and 1000.");
            }

            if (!string.IsNullOrEmpty(model.AiProvider) && Array.IndexOf(AiOptions.Providers, model.AiProvider) < 0)
            {
                return new AdminResult(false, "Choose OpenAI, Azure OpenAI or Anthropic.");
            }

            if (!Enum.TryParse<SuggestMode>(model.SuggestOnComments, true, out var suggest))
            {
                suggest = SuggestMode.Off;
            }

            // WebMCP needs screen help
            bool webMcp = model.WebMcpEnabled && model.ScreenHelpEnabled;

            await _settings.SetAsync(NextGenSettings.AiName, aiName, ct);
            await _settings.SetAsync(NextGenSettings.AnswerNewTickets, model.AnswerNewTickets.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.SuggestOnComments, suggest.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.KnowledgebaseEnabled, model.KnowledgebaseEnabled.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.PublicBaseUrl, baseUrl, ct);
            await _settings.SetAsync(NextGenSettings.IdleCloseHours, model.IdleCloseHours.ToString(CultureInfo.InvariantCulture), ct);
            await _settings.SetAsync(NextGenSettings.DailyTurnsPerCustomer, model.DailyTurnsPerCustomer.ToString(CultureInfo.InvariantCulture), ct);
            await _settings.SetAsync(NextGenSettings.InsightsEnabled, model.InsightsEnabled.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.AiProvider, model.AiProvider ?? "", ct);
            await _settings.SetAsync(NextGenSettings.AiModel, (model.AiModel ?? "").Trim(), ct);
            await _settings.SetAsync(NextGenSettings.AiEndpoint, (model.AiEndpoint ?? "").Trim(), ct);
            await _settings.SetAsync(NextGenSettings.McpCustomerEnabled, model.McpCustomerEnabled.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.McpAdminEnabled, model.McpAdminEnabled.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.McpScreenHelpEnabled, model.ScreenHelpEnabled.ToString(), ct);
            await _settings.SetAsync(NextGenSettings.McpWebMcpEnabled, webMcp.ToString(), ct);

            // The key is write-only: an empty box keeps what is saved
            if (!string.IsNullOrWhiteSpace(model.NewAiApiKey) && string.IsNullOrWhiteSpace(_config["Ai:ApiKey"]))
            {
                await _settings.SetAsync(NextGenSettings.AiApiKey, model.NewAiApiKey.Trim(), ct);
            }

            if (!model.Enabled)
            {
                await _settings.SetAsync(NextGenSettings.Enabled, "False", ct);
                return new AdminResult(true, "Saved. Next Generation App mode is off.");
            }

            // Turning the mode on (or keeping it on) needs every check to pass
            var checks = await _readiness.CheckAsync(ct);

            if (checks.Any(x => !x.Ok))
            {
                await _settings.SetAsync(NextGenSettings.Enabled, "False", ct);
                return new AdminResult(false, "Saved, but Next Generation App mode was not turned on: " + string.Join(" ", checks.Where(x => !x.Ok).Select(x => x.Message)), checks);
            }

            await _settings.SetAsync(NextGenSettings.Enabled, "True", ct);
            return new AdminResult(true, "Saved. Next Generation App mode is on.", checks);
        }

        /// <summary>
        /// The models that the connection typed on the settings page can use. The saved key only goes to
        /// the provider and endpoint it was saved for; for any other, the key must be typed again.
        /// </summary>
        public async Task<AiModelList> ListModelsAsync(HelpDeskActor actor, NextGenSettingsModel model, bool refresh, CancellationToken ct = default)
        {
            RequireSuperUser(actor);
            var saved = await _settings.GetAsync(ct);

            string provider = model.AiProvider ?? "";
            string endpoint = (model.AiEndpoint ?? "").Trim();
            string key = saved.AiKeyFromConfiguration ? "" : (model.NewAiApiKey ?? "").Trim();

            if (key.Length == 0 && !string.IsNullOrEmpty(saved.Ai.ApiKey))
            {
                if (provider != saved.Ai.Provider || (provider != AiOptions.Anthropic && endpoint != saved.Ai.Endpoint))
                {
                    return new AiModelList(Array.Empty<string>(), saved.AiKeyFromConfiguration
                        ? "Save to list the models of this connection."
                        : "Enter the API key for this connection to list its models.");
                }

                key = saved.Ai.ApiKey;
            }

            return await _models.ListAsync(provider, endpoint, key, refresh, ct);
        }

        /// <summary>Tests the saved AI connection and, when it passes, remembers its fingerprint.</summary>
        public async Task<AdminResult> TestAiAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            RequireSuperUser(actor);
            _settings.Refresh();
            var options = (await _settings.GetAsync(ct)).Ai;
            var result = await _clients.TestAsync(options, ct);

            await _settings.SetAsync(NextGenSettings.AiTestedFingerprint, result.Ok ? options.Fingerprint() : "", ct);
            return new AdminResult(result.Ok, result.Message);
        }

        /// <summary>
        /// Tests the connection typed on the settings page, before it is used. When it passes it is
        /// saved and its fingerprint remembered. When it fails the saved connection stays as it is.
        /// The main switch is never changed, so customers notice nothing of a test.
        /// </summary>
        public async Task<AdminResult> TestAiAsync(HelpDeskActor actor, NextGenSettingsModel model, CancellationToken ct = default)
        {
            RequireSuperUser(actor);

            if (Array.IndexOf(AiOptions.Providers, model.AiProvider) < 0)
            {
                return new AdminResult(false, "Choose OpenAI, Azure OpenAI or Anthropic.");
            }

            _settings.Refresh();
            var saved = await _settings.GetAsync(ct);
            bool newKey = !string.IsNullOrWhiteSpace(model.NewAiApiKey) && !saved.AiKeyFromConfiguration;

            var candidate = new AiOptions(model.AiProvider, (model.AiModel ?? "").Trim(), (model.AiEndpoint ?? "").Trim(),
                newKey ? model.NewAiApiKey.Trim() : saved.Ai.ApiKey);

            var result = await _clients.TestAsync(candidate, ct);

            if (!result.Ok)
            {
                if (candidate.Fingerprint() == saved.Ai.Fingerprint())
                {
                    // It is the saved connection that fails: the checks must say so
                    await _settings.SetAsync(NextGenSettings.AiTestedFingerprint, "", ct);
                    return new AdminResult(false, result.Message);
                }

                return new AdminResult(false, result.Message + " The connection was not saved.");
            }

            await _settings.SetAsync(NextGenSettings.AiProvider, candidate.Provider, ct);
            await _settings.SetAsync(NextGenSettings.AiModel, candidate.Model, ct);
            await _settings.SetAsync(NextGenSettings.AiEndpoint, candidate.Endpoint, ct);

            if (newKey)
            {
                await _settings.SetAsync(NextGenSettings.AiApiKey, candidate.ApiKey, ct);
            }

            await _settings.SetAsync(NextGenSettings.AiTestedFingerprint, candidate.Fingerprint(), ct);
            return new AdminResult(true, result.Message);
        }

        /// <summary>
        /// "Add this help desk": lists the help desk's own address as a site for screen
        /// help, by creating the customer page that holds it.
        /// </summary>
        public async Task<AdminResult> AddThisHelpDeskAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            RequireSuperUser(actor);
            var options = await _settings.GetAsync(ct);

            if (!NextGenSettings.IsValidPublicBaseUrl(options.PublicBaseUrl))
            {
                return new AdminResult(false, "Enter the site address first.");
            }

            string origin = KnowledgeStore.NormalizeOrigin(new Uri(options.PublicBaseUrl).GetLeftPart(UriPartial.Authority))!;
            var pages = await _kb.ListAsync(KbReader.Staff, ct);

            if (pages.Any(x => string.Equals(x.ScreenHelpOrigin, origin, StringComparison.OrdinalIgnoreCase)))
            {
                return new AdminResult(true, "This help desk is already listed.");
            }

            string appName = new GeneralSettings(_config.GetConnectionString("DefaultConnection")).ApplicationName;
            var saved = await _kb.SaveAsync(actor, new KbEdit(null, "Help-desk/Using-this-help-desk", "Using this help desk", "tickets; my tickets; profile", "help desk", KbAudience.Customer, null, origin,
                $"# Using this help desk\n\nThis page tells the assistant how to help you on {appName}.\n\n" +
                "- **Home**: ask a new question.\n- **My tickets**: see your tickets and their status. Open one to read it or add a comment.\n" +
                "- **Profile**: change your name and email address.\n\n" +
                "To add to a ticket, open it from **My tickets**, type in the comment box and choose **Save**.\n"), null, ct);

            return saved.Ok
                ? new AdminResult(true, "This help desk was added as a site. You can edit the page \"Using this help desk\" in the knowledgebase.")
                : new AdminResult(false, saved.Message ?? "The page could not be saved.");
        }
    }
}
