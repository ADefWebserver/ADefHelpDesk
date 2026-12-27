#nullable enable
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// Local test accounts, so that a developer (or an AI assistant helping one) can
    /// sign in through the normal sign-in page and test every role.
    ///
    /// They are created ONLY when the app runs in the Development environment AND
    /// DevTestAccounts:Enabled is true (set in appsettings.Development.json, which is
    /// not used in production). There is no sign-in shortcut: the accounts are ordinary
    /// accounts with passwords. Never turn this on for a site that others can reach.
    /// </summary>
    public sealed class DevTestAccounts : BackgroundService
    {
        public sealed class Account
        {
            public string UserName { get; set; } = "";
            public string Password { get; set; } = "";
            public string FirstName { get; set; } = "";
            public string LastName { get; set; } = "";
            public bool IsSuperUser { get; set; }
            /// <summary>Optional. The role is created if it does not exist.</summary>
            public string? Role { get; set; }
        }

        private readonly IServiceProvider _services;
        private readonly IConfiguration _config;
        private readonly IHostEnvironment _env;
        private readonly UpgradeGate _gate;
        private readonly ILogger<DevTestAccounts> _logger;

        public DevTestAccounts(IServiceProvider services, IConfiguration config, IHostEnvironment env, UpgradeGate gate, ILogger<DevTestAccounts> logger)
        {
            _services = services;
            _config = config;
            _env = env;
            _gate = gate;
            _logger = logger;
        }

        /// <summary>Both conditions must hold. Checked here, in one place.</summary>
        public static bool IsOn(IConfiguration config, IHostEnvironment env) =>
            env.IsDevelopment() && config.GetValue<bool>("DevTestAccounts:Enabled");

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!IsOn(_config, _env))
            {
                return;
            }

            // Wait until the database has been installed or upgraded
            while (!_gate.IsReady)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            try
            {
                var accounts = _config.GetSection("DevTestAccounts:Users").Get<List<Account>>() ?? new List<Account>();

                foreach (var account in accounts.Where(x => x.UserName.Length > 0 && x.Password.Length > 0))
                {
                    await EnsureAsync(account, stoppingToken);
                }

                _logger.LogWarning("Development test accounts are present: {Names}. They exist only because DevTestAccounts:Enabled is true in the Development environment.",
                    string.Join(", ", accounts.Select(x => x.UserName)));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The development test accounts could not be created.");
            }
        }

        private async Task EnsureAsync(Account account, CancellationToken ct)
        {
            using var scope = _services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ADefHelpDeskContext>>();

            // The sign-in account
            if (await users.FindByNameAsync(account.UserName) == null)
            {
                var created = await users.CreateAsync(new ApplicationUser { UserName = account.UserName, Email = account.UserName, EmailConfirmed = true }, account.Password);

                if (!created.Succeeded)
                {
                    _logger.LogWarning("Test account {Name} was not created: {Errors}", account.UserName, string.Join("; ", created.Errors.Select(x => x.Description)));
                    return;
                }
            }

            // The help desk user
            await using var context = await db.CreateDbContextAsync(ct);
            var user = await context.AdefHelpDeskUsers.FirstOrDefaultAsync(x => x.Username == account.UserName, ct);

            if (user == null)
            {
                user = new AdefHelpDeskUsers
                {
                    Username = account.UserName,
                    FirstName = account.FirstName,
                    LastName = account.LastName,
                    Email = account.UserName,
                    IsSuperUser = account.IsSuperUser,
                    Password = "",
                };
                context.AdefHelpDeskUsers.Add(user);
                await context.SaveChangesAsync(ct);
            }

            if (!string.IsNullOrWhiteSpace(account.Role))
            {
                var role = await context.AdefHelpDeskRoles.FirstOrDefaultAsync(x => x.RoleName == account.Role, ct);

                if (role == null)
                {
                    role = new AdefHelpDeskRoles { PortalId = -1, RoleName = account.Role };
                    context.AdefHelpDeskRoles.Add(role);
                    await context.SaveChangesAsync(ct);
                }

                if (!await context.AdefHelpDeskUserRoles.AnyAsync(x => x.UserId == user.UserId && x.RoleId == role.Id, ct))
                {
                    context.AdefHelpDeskUserRoles.Add(new AdefHelpDeskUserRoles { UserId = user.UserId, RoleId = role.Id });
                    await context.SaveChangesAsync(ct);
                }
            }
        }
    }
}
