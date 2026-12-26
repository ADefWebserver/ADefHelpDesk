#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public sealed record ReadinessItem(string Key, bool Ok, string Message, string FixUrl);

    /// <summary>The checks that must all pass before Next Generation App mode can be turned on.</summary>
    public sealed class NextGenReadiness
    {
        private readonly NextGenSettings _settings;
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly ILogStore _logStore;
        private readonly IConfiguration _config;

        public NextGenReadiness(NextGenSettings settings, IDbContextFactory<ADefHelpDeskContext> db, ILogStore logStore, IConfiguration config)
        {
            _settings = settings;
            _db = db;
            _logStore = logStore;
            _config = config;
        }

        public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(CancellationToken ct = default)
        {
            var items = new List<ReadinessItem>();
            _settings.Refresh();
            var options = await _settings.GetAsync(ct);

            // AI connection
            items.Add(options.AiTested
                ? new ReadinessItem("Ai", true, "The AI connection passed its test.", "nextgensettings")
                : new ReadinessItem("Ai", false, options.Ai.IsComplete
                    ? "The AI connection changed since it was last tested. Click Test."
                    : "Choose an AI provider, model and key, then click Test.", "nextgensettings"));

            // Catch-all role
            await using (var context = await _db.CreateDbContextAsync(ct))
            {
                var catchAll = await context.AdefHelpDeskAiRole.Where(x => x.IsCatchAll).Select(x => x.RoleId).ToListAsync(ct);

                if (catchAll.Count != 1)
                {
                    items.Add(new ReadinessItem("CatchAll", false, "Choose one role as the catch-all for tickets no other role fits.", "userassignmentroles"));
                }
                else
                {
                    int roleId = catchAll[0];
                    bool hasMember = await context.AdefHelpDeskUserRoles.AnyAsync(x => x.RoleId == roleId, ct);
                    items.Add(hasMember
                        ? new ReadinessItem("CatchAll", true, "A catch-all role is chosen and has members.", "userassignmentroles")
                        : new ReadinessItem("CatchAll", false, "The catch-all role has no members. Add at least one user to it.", "usermanager"));
                }
            }

            // Email
            var general = new GeneralSettings(_config.GetConnectionString("DefaultConnection"));
            bool email = !string.IsNullOrWhiteSpace(general.SMTPServer) && !string.IsNullOrWhiteSpace(general.SMTPFromEmail);
            items.Add(new ReadinessItem("Email", email,
                email ? "An SMTP server and from-address are set." : "Set the SMTP server and the from-address.", "emailadmin"));

            // Site address
            bool site = NextGenSettings.IsValidPublicBaseUrl(options.PublicBaseUrl);
            items.Add(new ReadinessItem("SiteAddress", site,
                site ? "The site address is set." : "Enter the public address of this help desk (https://...). It is used for links in email.", "nextgensettings"));

            // Log storage
            try
            {
                await _logStore.ProbeAsync(ct);
                items.Add(new ReadinessItem("LogStorage", true, "Log storage can be written, read and deleted.", "systemlogs"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                items.Add(new ReadinessItem("LogStorage", false, "Log storage is not working: " + ex.GetBaseException().Message, "systemlogs"));
            }

            return items;
        }
    }
}
