#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen
{
    public sealed record AiRoleInfo(int RoleId, string RoleName, string TicketDescription, bool IsCatchAll,
        bool SuggestOnComments, bool CanApproveKb, int MemberCount, byte[]? RowVer);

    public sealed record AiRoleSaveResult(bool Ok, string? Message, bool Conflict = false);

    /// <summary>
    /// The plain-language description of each role, used to route tickets, plus the
    /// catch-all flag and AI permissions. Stored in a side table, so an API client that
    /// updates a role cannot blank a description it does not know about.
    /// </summary>
    public sealed class AiRoleService
    {
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;

        public AiRoleService(IDbContextFactory<ADefHelpDeskContext> db)
        {
            _db = db;
        }

        public async Task<IReadOnlyList<AiRoleInfo>> GetAllAsync(CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);

            var roles = await context.AdefHelpDeskRoles.AsNoTracking().OrderBy(x => x.RoleName).ToListAsync(ct);
            var extra = await context.AdefHelpDeskAiRole.AsNoTracking().ToDictionaryAsync(x => x.RoleId, ct);
            var members = await context.AdefHelpDeskUserRoles.AsNoTracking()
                .GroupBy(x => x.RoleId).Select(g => new { RoleId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.RoleId, x => x.Count, ct);

            return roles.Select(role =>
            {
                extra.TryGetValue(role.Id, out var ai);
                members.TryGetValue(role.Id, out int count);
                return new AiRoleInfo(role.Id, role.RoleName, ai?.TicketDescription ?? "", ai?.IsCatchAll ?? false,
                    ai?.SuggestOnComments ?? false, ai?.CanApproveKb ?? false, count, ai?.RowVer);
            }).ToList();
        }

        /// <summary>The one catch-all role, or null when none (or, wrongly, several) is chosen.</summary>
        public async Task<AiRoleInfo?> CatchAllAsync(CancellationToken ct = default)
        {
            var all = (await GetAllAsync(ct)).Where(x => x.IsCatchAll).ToList();
            return all.Count == 1 ? all[0] : null;
        }

        public async Task<AiRoleSaveResult> SaveAsync(HelpDeskActor actor, int roleId, string ticketDescription, bool isCatchAll,
            bool suggestOnComments, bool canApproveKb, byte[]? expectedRowVer, CancellationToken ct = default)
        {
            if (!actor.IsSuperUser)
            {
                return new AiRoleSaveResult(false, "Must be a Super Administrator to change roles.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);

            if (!await context.AdefHelpDeskRoles.AnyAsync(x => x.Id == roleId, ct))
            {
                return new AiRoleSaveResult(false, "The role no longer exists.");
            }

            if (isCatchAll)
            {
                var other = await (from ai in context.AdefHelpDeskAiRole
                                   join role in context.AdefHelpDeskRoles on ai.RoleId equals role.Id
                                   where ai.IsCatchAll && ai.RoleId != roleId
                                   select role.RoleName).FirstOrDefaultAsync(ct);

                if (other != null)
                {
                    return new AiRoleSaveResult(false, $"\"{other}\" is already the catch-all role. There can be only one: turn it off there first.");
                }
            }

            var row = await context.AdefHelpDeskAiRole.FirstOrDefaultAsync(x => x.RoleId == roleId, ct);

            if (row == null)
            {
                row = new AdefHelpDeskAiRole { RoleId = roleId };
                context.AdefHelpDeskAiRole.Add(row);
            }
            else if (expectedRowVer != null && !row.RowVer.SequenceEqual(expectedRowVer))
            {
                return new AiRoleSaveResult(false, "Someone else changed this role. Reload and try again.", true);
            }

            row.TicketDescription = (ticketDescription ?? "").Trim();
            row.IsCatchAll = isCatchAll;
            row.SuggestOnComments = suggestOnComments;
            row.CanApproveKb = canApproveKb;

            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new AiRoleSaveResult(false, "Someone else changed this role. Reload and try again.", true);
            }
            catch (DbUpdateException)
            {
                // The unique index allows one catch-all only
                return new AiRoleSaveResult(false, "Another role is already the catch-all. There can be only one.");
            }

            return new AiRoleSaveResult(true, null);
        }

        /// <summary>
        /// Saves several descriptions together (the conflict wizard's last step).
        /// Nothing is saved if any of the roles changed since it was read.
        /// </summary>
        public async Task<AiRoleSaveResult> SaveDescriptionsAsync(HelpDeskActor actor, IReadOnlyDictionary<int, string> descriptions,
            IReadOnlyDictionary<int, byte[]?> expectedRowVers, CancellationToken ct = default)
        {
            if (!actor.IsSuperUser)
            {
                return new AiRoleSaveResult(false, "Must be a Super Administrator to change roles.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            foreach (var (roleId, description) in descriptions)
            {
                var row = await context.AdefHelpDeskAiRole.FirstOrDefaultAsync(x => x.RoleId == roleId, ct);
                expectedRowVers.TryGetValue(roleId, out var expected);

                if (row == null)
                {
                    if (expected != null || !await context.AdefHelpDeskRoles.AnyAsync(x => x.Id == roleId, ct))
                    {
                        return new AiRoleSaveResult(false, "The roles changed while you were working. The descriptions are compared again.", true);
                    }

                    context.AdefHelpDeskAiRole.Add(new AdefHelpDeskAiRole { RoleId = roleId, TicketDescription = (description ?? "").Trim() });
                }
                else
                {
                    if (expected == null || !row.RowVer.SequenceEqual(expected))
                    {
                        return new AiRoleSaveResult(false, "The roles changed while you were working. The descriptions are compared again.", true);
                    }

                    row.TicketDescription = (description ?? "").Trim();
                }
            }

            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new AiRoleSaveResult(false, "The roles changed while you were working. The descriptions are compared again.", true);
            }

            await transaction.CommitAsync(ct);
            return new AiRoleSaveResult(true, null);
        }

        /// <summary>True when the role is the catch-all, which cannot be deleted.</summary>
        public static bool IsCatchAll(string connection, int roleId)
        {
            try
            {
                using var conn = new Microsoft.Data.SqlClient.SqlConnection(connection);
                conn.Open();
                using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
                    "IF OBJECT_ID('ADefHelpDesk_AiRole') IS NOT NULL SELECT COUNT(*) FROM ADefHelpDesk_AiRole WHERE RoleID = @id AND IsCatchAll = 1 ELSE SELECT 0", conn);
                cmd.Parameters.AddWithValue("@id", roleId);
                return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
