#nullable enable
using ADefHelpDeskWebApp.Classes;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    /// <summary>Fixed limits for customers. They are not settings.</summary>
    public static class NextGenLimits
    {
        public const int MaxOpenTickets = 2;
        public const int MaxMessageChars = 4000;
        public const int MaxTurns = 10;
    }

    public enum SuggestMode { Off, All, Roles }

    /// <summary>The AI connection. The key never leaves the server.</summary>
    public sealed record AiOptions(string Provider, string Model, string Endpoint, string ApiKey)
    {
        public const string OpenAI = "OpenAI";
        public const string AzureOpenAI = "AzureOpenAI";
        public const string Anthropic = "Anthropic";
        public static readonly string[] Providers = { OpenAI, AzureOpenAI, Anthropic };

        public bool IsComplete =>
            Array.IndexOf(Providers, Provider) >= 0
            && !string.IsNullOrWhiteSpace(Model)
            && !string.IsNullOrWhiteSpace(ApiKey)
            && (Provider != AzureOpenAI || !string.IsNullOrWhiteSpace(Endpoint));

        /// <summary>A hash of the connection. Any change to provider, model, endpoint or key changes it.</summary>
        public string Fingerprint()
        {
            string text = string.Join("\n", Provider, Model, Endpoint, ApiKey);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
    }

    /// <summary>Every Next Generation setting, read once. A missing or invalid row gives its default.</summary>
    public sealed record NextGenOptions
    {
        public bool Enabled { get; init; }
        public string AiName { get; init; } = "AI Assistant";
        public bool AnswerNewTickets { get; init; } = true;
        public SuggestMode SuggestOnComments { get; init; } = SuggestMode.Off;
        public bool KnowledgebaseEnabled { get; init; } = true;
        public string PublicBaseUrl { get; init; } = "";
        public int IdleCloseHours { get; init; } = 24;
        public int DailyTurnsPerCustomer { get; init; } = 40;
        public bool InsightsEnabled { get; init; }
        public AiOptions Ai { get; init; } = new("", "", "", "");
        /// <summary>True when the key comes from host configuration, so it cannot be changed on the settings page.</summary>
        public bool AiKeyFromConfiguration { get; init; }
        public string AiTestedFingerprint { get; init; } = "";
        public bool McpCustomerEnabled { get; init; }
        public bool McpAdminEnabled { get; init; }
        public bool ScreenHelpEnabled { get; init; }
        public bool WebMcpEnabled { get; init; }
        public DateTime? LastInsightsUtc { get; init; }

        /// <summary>The AI connection passed its test and has not changed since.</summary>
        public bool AiTested => Ai.IsComplete && AiTestedFingerprint == Ai.Fingerprint();
    }

    /// <summary>
    /// Reads and writes the Next Generation settings in ADefHelpDesk_Settings.
    /// GeneralSettings is not extended, because there one missing row blanks everything.
    /// </summary>
    public sealed class NextGenSettings
    {
        public const string Enabled = "NextGen:Enabled";
        public const string AiName = "NextGen:AiName";
        public const string AnswerNewTickets = "NextGen:AnswerNewTickets";
        public const string SuggestOnComments = "NextGen:SuggestOnComments";
        public const string KnowledgebaseEnabled = "NextGen:KnowledgebaseEnabled";
        public const string PublicBaseUrl = "NextGen:PublicBaseUrl";
        public const string IdleCloseHours = "NextGen:IdleCloseHours";
        public const string DailyTurnsPerCustomer = "NextGen:DailyTurnsPerCustomer";
        public const string InsightsEnabled = "NextGen:InsightsEnabled";
        public const string AiProvider = "Ai:Provider";
        public const string AiModel = "Ai:Model";
        public const string AiEndpoint = "Ai:Endpoint";
        public const string AiApiKey = "Ai:ApiKey";
        public const string AiTestedFingerprint = "Ai:TestedFingerprint";
        public const string McpCustomerEnabled = "Mcp:CustomerEnabled";
        public const string McpAdminEnabled = "Mcp:AdminEnabled";
        public const string McpScreenHelpEnabled = "Mcp:ScreenHelpEnabled";
        public const string McpWebMcpEnabled = "Mcp:WebMcpEnabled";
        public const string LastInsightsUtc = "Worker:LastInsightsUtc";

        private readonly IConfiguration _config;
        private readonly object _gate = new();
        private NextGenOptions? _cached;
        private DateTime _cachedAtUtc = DateTime.MinValue;

        public NextGenSettings(IConfiguration config)
        {
            _config = config;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        /// <summary>The settings, at most 5 seconds old, so a switch turned off takes effect on every server quickly.</summary>
        public async Task<NextGenOptions> GetAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (_cached != null && (DateTime.UtcNow - _cachedAtUtc).TotalSeconds < 5)
                {
                    return _cached;
                }
            }

            NextGenOptions options;
            try
            {
                options = Build(await SettingsTable.GetAllAsync(Connection, ct));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // No database or no settings table yet: everything is off
                options = Build(new Dictionary<string, string>());
            }

            lock (_gate)
            {
                _cached = options;
                _cachedAtUtc = DateTime.UtcNow;
            }

            return options;
        }

        public async Task SetAsync(string name, string value, CancellationToken ct = default)
        {
            await SettingsTable.SetAsync(Connection, name, value ?? "", ct);
            Refresh();
        }

        public void Refresh()
        {
            lock (_gate)
            {
                _cached = null;
            }
        }

        private NextGenOptions Build(Dictionary<string, string> rows)
        {
            string Text(string name, string fallback = "") =>
                rows.TryGetValue(name, out var value) && value != null ? value.Trim() : fallback;

            bool Flag(string name, bool fallback) =>
                bool.TryParse(Text(name), out bool value) ? value : fallback;

            int Number(string name, int fallback, int min, int max) =>
                int.TryParse(Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max ? value : fallback;

            // Host configuration overrides the table, which keeps the key out of the database
            string configKey = _config["Ai:ApiKey"] ?? "";
            bool keyFromConfig = !string.IsNullOrWhiteSpace(configKey);

            string aiName = Text(AiName, "AI Assistant");
            if (aiName.Length == 0 || aiName.Length > 50)
            {
                aiName = "AI Assistant";
            }

            return new NextGenOptions
            {
                Enabled = Flag(Enabled, false),
                AiName = aiName,
                AnswerNewTickets = Flag(AnswerNewTickets, true),
                SuggestOnComments = Enum.TryParse<SuggestMode>(Text(SuggestOnComments), true, out var mode) ? mode : SuggestMode.Off,
                KnowledgebaseEnabled = Flag(KnowledgebaseEnabled, true),
                PublicBaseUrl = Text(PublicBaseUrl).TrimEnd('/'),
                IdleCloseHours = Number(IdleCloseHours, 24, 1, 720),
                DailyTurnsPerCustomer = Number(DailyTurnsPerCustomer, 40, 1, 1000),
                InsightsEnabled = Flag(InsightsEnabled, false),
                Ai = new AiOptions(Text(AiProvider), Text(AiModel), Text(AiEndpoint), keyFromConfig ? configKey.Trim() : Text(AiApiKey)),
                AiKeyFromConfiguration = keyFromConfig,
                AiTestedFingerprint = Text(AiTestedFingerprint),
                McpCustomerEnabled = Flag(McpCustomerEnabled, false),
                McpAdminEnabled = Flag(McpAdminEnabled, false),
                ScreenHelpEnabled = Flag(McpScreenHelpEnabled, false),
                WebMcpEnabled = Flag(McpWebMcpEnabled, false),
                LastInsightsUtc = DateTime.TryParse(Text(LastInsightsUtc), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var last) ? last : null,
            };
        }

        /// <summary>An absolute https address; http is allowed for localhost only.</summary>
        public static bool IsValidPublicBaseUrl(string? value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.Scheme == Uri.UriSchemeHttps
                || (uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)));
        }
    }
}
