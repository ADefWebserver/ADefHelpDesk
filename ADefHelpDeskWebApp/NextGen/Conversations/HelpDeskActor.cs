#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public enum ActorChannel { Web, Mcp, Worker }

    /// <summary>
    /// Who is acting. Every new service takes an actor, never a user name from the
    /// caller, and the actor is always loaded fresh from the database.
    /// </summary>
    public sealed record HelpDeskActor(int UserId, string UserName, string Email, bool IsSuperUser,
        IReadOnlySet<int> RoleIds, ActorChannel Channel)
    {
        /// <summary>Same rule as today: a superuser, or a member of any role.</summary>
        public bool IsStaff => IsSuperUser || RoleIds.Count > 0;

        public string FirstName { get; init; } = "";
        public string LastName { get; init; } = "";
        public string DisplayName => (FirstName + " " + LastName).Trim() is { Length: > 0 } name ? name : UserName;

        /// <summary>The background worker. It owns no tickets and belongs to no role.</summary>
        public static HelpDeskActor Worker { get; } =
            new(0, "[Worker]", "", true, new HashSet<int>(), ActorChannel.Worker);
    }

    public interface IActorResolver
    {
        /// <summary>Null when there is no help desk user with an id above 0.</summary>
        Task<HelpDeskActor?> FromPrincipalAsync(ClaimsPrincipal? user, CancellationToken ct = default);
        Task<HelpDeskActor?> FromUserIdAsync(int userId, ActorChannel channel, CancellationToken ct = default);
    }

    public sealed class ActorResolver : IActorResolver
    {
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;

        public ActorResolver(IDbContextFactory<ADefHelpDeskContext> db)
        {
            _db = db;
        }

        public async Task<HelpDeskActor?> FromPrincipalAsync(ClaimsPrincipal? user, CancellationToken ct = default)
        {
            string? name = user?.Identity?.IsAuthenticated == true ? user.Identity.Name : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            var row = await context.AdefHelpDeskUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Username == name, ct);
            return row == null ? null : await BuildAsync(context, row, ActorChannel.Web, ct);
        }

        public async Task<HelpDeskActor?> FromUserIdAsync(int userId, ActorChannel channel, CancellationToken ct = default)
        {
            if (userId < 1)
            {
                return null;
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            var row = await context.AdefHelpDeskUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
            return row == null ? null : await BuildAsync(context, row, channel, ct);
        }

        private static async Task<HelpDeskActor?> BuildAsync(ADefHelpDeskContext context, AdefHelpDeskUsers row, ActorChannel channel, CancellationToken ct)
        {
            if (row.UserId < 1)
            {
                return null;
            }

            var roles = await context.AdefHelpDeskUserRoles.AsNoTracking()
                .Where(x => x.UserId == row.UserId).Select(x => x.RoleId).ToListAsync(ct);

            return new HelpDeskActor(row.UserId, row.Username, row.Email ?? "", row.IsSuperUser, roles.ToHashSet(), channel)
            {
                FirstName = row.FirstName ?? "",
                LastName = row.LastName ?? "",
            };
        }
    }
}
