#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    public static class McpScopes
    {
        public const string Customer = "customer";

        /// <summary>Administrator endpoint: ticket and knowledgebase work.</summary>
        public const string Admin = "admin";

        /// <summary>
        /// Administrator endpoint: the same, and also users, roles, settings, API accounts and system files.
        /// For Super Administrators only. Apart, because an AI app that reads tickets reads text written by
        /// customers, and should not hold a token that can change accounts. The column has 10 characters.
        /// </summary>
        public const string AdminManage = "manage";

        public static bool IsAdminEndpoint(string scope) => scope is Admin or AdminManage;
    }

    public sealed record McpTokenInfo(int TokenId, string Name, string Scope, string Prefix, DateTime ExpiresUtc, DateTime? LastUsedUtc, DateTime? RevokedUtc);
    public sealed record McpTokenCreated(bool Ok, string? Message, string? Token, McpTokenInfo? Info);
    public sealed record McpTokenIdentity(int TokenId, int UserId, string Scope);

    /// <summary>
    /// Personal access tokens for MCP, tied to a help desk user. A token is 32 random
    /// bytes, shown once and stored only as a SHA-256 hash. Tokens expire (90 days by
    /// default, 365 at most) and can be revoked. They can be made on the web page only:
    /// an MCP token cannot create an MCP token.
    /// </summary>
    public sealed class McpTokenService
    {
        public const string TokenPrefix = "adhd_";
        public const int DefaultDays = 90;
        public const int MaxDays = 365;

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;

        public McpTokenService(IDbContextFactory<ADefHelpDeskContext> db)
        {
            _db = db;
        }

        public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

        private static McpTokenInfo Info(AdefHelpDeskMcpToken x) => new(x.TokenId, x.Name, x.Scope, x.Prefix, x.ExpiresUtc, x.LastUsedUtc, x.RevokedUtc);

        public async Task<McpTokenCreated> CreateAsync(HelpDeskActor actor, string name, string scope, int days, CancellationToken ct = default)
        {
            if (actor.Channel != ActorChannel.Web || actor.UserId < 1)
            {
                return new McpTokenCreated(false, "Access tokens can only be created on the Access Tokens page.", null, null);
            }

            scope = McpScopes.IsAdminEndpoint(scope) ? scope : McpScopes.Customer;

            if (scope == McpScopes.Admin && !actor.IsStaff)
            {
                return new McpTokenCreated(false, "Only staff can create a token for the administrator endpoint.", null, null);
            }

            if (scope == McpScopes.AdminManage && !actor.IsSuperUser)
            {
                return new McpTokenCreated(false, "Only a Super Administrator can create a token for the management tools.", null, null);
            }

            name = (name ?? "").Trim();
            if (name.Length == 0 || name.Length > 100)
            {
                return new McpTokenCreated(false, "Give the token a name of up to 100 characters, such as the device or tool that will use it.", null, null);
            }

            days = Math.Clamp(days <= 0 ? DefaultDays : days, 1, MaxDays);

            string token = TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var row = new AdefHelpDeskMcpToken
            {
                UserId = actor.UserId,
                Name = name,
                Scope = scope,
                TokenHash = Hash(token),
                Prefix = token.Substring(0, 10),
                ExpiresUtc = DateTime.UtcNow.AddDays(days),
            };

            await using var context = await _db.CreateDbContextAsync(ct);
            context.AdefHelpDeskMcpToken.Add(row);
            await context.SaveChangesAsync(ct);

            return new McpTokenCreated(true, null, token, Info(row));
        }

        /// <summary>The actor's own tokens. Never the token itself: only its first characters.</summary>
        public async Task<IReadOnlyList<McpTokenInfo>> ListAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            return (await context.AdefHelpDeskMcpToken.AsNoTracking().Where(x => x.UserId == actor.UserId)
                .OrderByDescending(x => x.TokenId).ToListAsync(ct)).Select(Info).ToList();
        }

        public async Task<bool> RevokeAsync(HelpDeskActor actor, int tokenId, CancellationToken ct = default)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            var row = await context.AdefHelpDeskMcpToken.FirstOrDefaultAsync(x => x.TokenId == tokenId && x.UserId == actor.UserId, ct);

            if (row == null)
            {
                return false;
            }

            row.RevokedUtc ??= DateTime.UtcNow;
            await context.SaveChangesAsync(ct);
            return true;
        }

        /// <summary>Checked on every call: the token exists, is not expired or revoked, and its user still exists.</summary>
        public async Task<McpTokenIdentity?> ValidateAsync(string? token, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length > 200)
            {
                return null;
            }

            byte[] hash = Hash(token);
            await using var context = await _db.CreateDbContextAsync(ct);
            var row = await context.AdefHelpDeskMcpToken.FirstOrDefaultAsync(x => x.TokenHash == hash, ct);

            if (row == null || row.RevokedUtc != null || row.ExpiresUtc <= DateTime.UtcNow)
            {
                return null;
            }

            if (!await context.AdefHelpDeskUsers.AnyAsync(x => x.UserId == row.UserId, ct))
            {
                return null;
            }

            // At most one write a minute per token
            if (row.LastUsedUtc == null || (DateTime.UtcNow - row.LastUsedUtc.Value).TotalSeconds > 60)
            {
                row.LastUsedUtc = DateTime.UtcNow;
                await context.SaveChangesAsync(ct);
            }

            return new McpTokenIdentity(row.TokenId, row.UserId, row.Scope);
        }
    }
}
