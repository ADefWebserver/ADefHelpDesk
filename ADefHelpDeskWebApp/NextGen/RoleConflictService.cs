#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen.Ai;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    /// <summary>One problem between role descriptions. Kind is Overlap, Contradiction or Gap.</summary>
    public sealed record RoleConflict(string Kind, int[] RoleIds, string Explanation, string ExampleTicket,
        IReadOnlyDictionary<int, string> ProposedDescriptions);

    /// <summary>
    /// The conflict wizard's AI step: compares every role description and proposes
    /// changes. It only proposes; nothing is saved until the wizard's last step.
    /// </summary>
    public sealed class RoleConflictService
    {
        private readonly IAiClientProvider _clients;
        private readonly AiRoleService _roles;
        private readonly IConfiguration _config;

        public RoleConflictService(IAiClientProvider clients, AiRoleService roles, IConfiguration config)
        {
            _clients = clients;
            _roles = roles;
            _config = config;
        }

        private sealed class ConflictsJson
        {
            public List<ConflictJson>? Conflicts { get; set; }
        }

        private sealed class ConflictJson
        {
            public string? Kind { get; set; }
            public List<int>? RoleIds { get; set; }
            public string? Explanation { get; set; }
            public string? ExampleTicket { get; set; }
            public Dictionary<string, string>? ProposedDescriptions { get; set; }
        }

        /// <summary>Throws when the AI call fails; the descriptions are unchanged either way.</summary>
        public async Task<IReadOnlyList<RoleConflict>> FindAsync(HelpDeskActor actor, IReadOnlyList<AiRoleInfo> roles, CancellationToken ct = default)
        {
            if (!actor.IsSuperUser)
            {
                throw new UnauthorizedAccessException("Must be a Super Administrator.");
            }

            var teams = new StringBuilder();
            foreach (var role in roles)
            {
                teams.AppendLine($"- id {role.RoleId}: {role.RoleName}{(role.IsCatchAll ? " (catch-all)" : "")}");
                teams.AppendLine(AiJson.Quote("description", role.TicketDescription));
            }

            string appName = new GeneralSettings(_config.GetConnectionString("DefaultConnection")).ApplicationName;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));

            var client = await _clients.GetAsync(ct);
            var result = await AiToolLoop.RunAsync(client, new List<ChatMessage>
            {
                new(ChatRole.System, Prompts.RoleConflicts(string.IsNullOrWhiteSpace(appName) ? "the help desk" : appName)),
                new(ChatRole.User, "Teams:\n" + teams),
            }, Array.Empty<AIFunction>(), 1, 12000, null, timeout.Token);

            var parsed = AiJson.Read<ConflictsJson>(result.Text)
                ?? throw new InvalidOperationException("The AI's answer could not be read. Please try again.");

            var known = roles.Select(x => x.RoleId).ToHashSet();
            var conflicts = new List<RoleConflict>();

            foreach (var item in parsed.Conflicts ?? new List<ConflictJson>())
            {
                var ids = (item.RoleIds ?? new List<int>()).Where(known.Contains).Distinct().ToArray();
                var proposed = new Dictionary<int, string>();

                foreach (var (key, value) in item.ProposedDescriptions ?? new Dictionary<string, string>())
                {
                    // Only listed roles can get a new description
                    if (int.TryParse(key, out int id) && known.Contains(id) && !string.IsNullOrWhiteSpace(value))
                    {
                        proposed[id] = value.Trim();
                    }
                }

                if (ids.Length == 0 && proposed.Count == 0)
                {
                    continue;
                }

                string kind = item.Kind is "Overlap" or "Contradiction" or "Gap" ? item.Kind : "Overlap";
                conflicts.Add(new RoleConflict(kind, ids.Length > 0 ? ids : proposed.Keys.ToArray(),
                    (item.Explanation ?? "").Trim(), (item.ExampleTicket ?? "").Trim(), proposed));
            }

            return conflicts;
        }
    }
}
