#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Knowledge
{
    /// <summary>Customer sees pages with Audience = Customer only. The filter is applied here, in the store.</summary>
    public enum KbReader { Customer, Staff }
    public enum KbSaveStatus { Saved, Conflict, PathExists, TooLarge, NotAllowed, Invalid, NotFound }

    public static class KbAudience
    {
        public const string Internal = "Internal";
        public const string Customer = "Customer";
        public static string Normalize(string? value) =>
            string.Equals(value, Customer, StringComparison.OrdinalIgnoreCase) ? Customer : Internal;
    }

    public static class KbProposalKind
    {
        public const string NewPage = "NewPage";
        public const string EditPage = "EditPage";
        public const string ProcessNote = "ProcessNote";
    }

    public static class KbProposalState
    {
        public const string Pending = "Pending";
        public const string Applied = "Applied";
        public const string Rejected = "Rejected";
        public const string Stale = "Stale";
    }

    public sealed record KbNode(int PageId, string Path, string Title, string Audience, string? ScreenHelpOrigin);
    public sealed record KbPageView(int PageId, string Path, string Title, string Aliases, string Tags, string Audience,
        int? RoleId, string? ScreenHelpOrigin, string Markdown, byte[] RowVer, DateTime UpdatedUtc, int UpdatedByUserId);
    public sealed record KbHit(string Path, string Title, string Audience, double Score, string Snippet);
    public sealed record KbEdit(int? PageId, string Path, string Title, string Aliases, string Tags, string Audience,
        int? RoleId, string? ScreenHelpOrigin, string Markdown);
    public sealed record KbSaveResult(KbSaveStatus Status, int? PageId, byte[]? RowVer, string? Message)
    {
        public bool Ok => Status == KbSaveStatus.Saved;
    }
    public sealed record KbProposalDraft(string Kind, int? PageId, string Path, string Title, string Audience,
        string Markdown, string Reason, int? TaskId);
    public sealed record KbProposalView(int ProposalId, string Kind, int? PageId, string Path, string Title, string Audience,
        string Markdown, string Reason, int? TaskId, string State, DateTime CreatedUtc, string? CurrentMarkdown, string? CurrentTitle, bool BaseChanged);
    public sealed record KbVersion(int PageId, int VersionNumber, string Title, string Audience, string? ScreenHelpOrigin,
        string Markdown, int ChangedByUserId, DateTime ChangedUtc, int? ProposalId);

    public interface IKnowledgeStore
    {
        Task<IReadOnlyList<KbNode>> ListAsync(KbReader reader, CancellationToken ct = default);
        Task<KbPageView?> ReadAsync(KbReader reader, string path, CancellationToken ct = default);
        Task<IReadOnlyList<KbHit>> SearchAsync(KbReader reader, string query, int top = 10, CancellationToken ct = default);
        Task<KbSaveResult> SaveAsync(HelpDeskActor actor, KbEdit edit, byte[]? expectedRowVer, CancellationToken ct = default);
        /// <summary>Soft delete.</summary>
        Task<KbSaveResult> DeleteAsync(HelpDeskActor actor, int pageId, byte[] expectedRowVer, CancellationToken ct = default);
        Task<int> ProposeAsync(HelpDeskActor actor, KbProposalDraft draft, CancellationToken ct = default);
        Task<KbSaveResult> ApplyAsync(HelpDeskActor actor, int proposalId, KbEdit? edited, CancellationToken ct = default);
        /// <summary>False when the proposal was already applied, rejected or stale.</summary>
        Task<bool> RejectAsync(HelpDeskActor actor, int proposalId, CancellationToken ct = default);
        Task<IReadOnlyList<KbProposalView>> ListProposalsAsync(HelpDeskActor actor, string state, CancellationToken ct = default);
        Task<IReadOnlyList<KbVersion>> ListVersionsAsync(HelpDeskActor actor, int pageId, CancellationToken ct = default);
        Task<KbSaveResult> RestoreAsync(HelpDeskActor actor, int pageId, int versionNumber, byte[] expectedRowVer, CancellationToken ct = default);
        /// <summary>Superusers, and members of a role with CanApproveKb.</summary>
        Task<bool> CanApproveAsync(HelpDeskActor actor, CancellationToken ct = default);
    }

    /// <summary>
    /// The knowledgebase: linked Markdown pages in SQL with scored keyword search, after
    /// the design of AIStoryBuilders (MIT). Pages are cached in memory per server; every
    /// read first checks KbState.Version, so several servers stay in step and a page made
    /// internal disappears for customers at once.
    /// </summary>
    public sealed class KnowledgeStore : IKnowledgeStore
    {
        /// <summary>256 KB of UTF-8 per page.</summary>
        public const int MaxPageBytes = 256 * 1024;

        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly SemaphoreSlim _loadGate = new(1, 1);
        private long _cachedVersion = -1;
        private List<AdefHelpDeskKbPage> _cache = new();

        public KnowledgeStore(IDbContextFactory<ADefHelpDeskContext> db)
        {
            _db = db;
        }

        // ---- Cache ------------------------------------------------------------

        private async Task<List<AdefHelpDeskKbPage>> PagesAsync(CancellationToken ct)
        {
            await using var context = await _db.CreateDbContextAsync(ct);
            long version = await context.AdefHelpDeskKbState.AsNoTracking().Select(x => x.Version).FirstOrDefaultAsync(ct);

            if (version == Interlocked.Read(ref _cachedVersion))
            {
                return _cache;
            }

            await _loadGate.WaitAsync(ct);
            try
            {
                // Read the version again together with the pages, so the two belong together
                version = await context.AdefHelpDeskKbState.AsNoTracking().Select(x => x.Version).FirstOrDefaultAsync(ct);

                if (version != Interlocked.Read(ref _cachedVersion))
                {
                    _cache = await context.AdefHelpDeskKbPage.AsNoTracking().Where(x => !x.IsDeleted).OrderBy(x => x.Path).ToListAsync(ct);
                    Interlocked.Exchange(ref _cachedVersion, version);
                }

                return _cache;
            }
            finally
            {
                _loadGate.Release();
            }
        }

        private static IEnumerable<AdefHelpDeskKbPage> Visible(IEnumerable<AdefHelpDeskKbPage> pages, KbReader reader) =>
            reader == KbReader.Staff ? pages : pages.Where(x => x.Audience == KbAudience.Customer);

        private static KbPageView View(AdefHelpDeskKbPage p) => new(p.PageId, p.Path, p.Title, p.Aliases, p.Tags, p.Audience,
            p.RoleId, p.ScreenHelpOrigin, p.Markdown, p.RowVer, p.UpdatedUtc, p.UpdatedByUserId);

        // ---- Read -------------------------------------------------------------

        public async Task<IReadOnlyList<KbNode>> ListAsync(KbReader reader, CancellationToken ct = default) =>
            Visible(await PagesAsync(ct), reader)
                .Select(x => new KbNode(x.PageId, x.Path, x.Title, x.Audience, x.ScreenHelpOrigin)).ToList();

        public async Task<KbPageView?> ReadAsync(KbReader reader, string path, CancellationToken ct = default)
        {
            string wanted = NormalizePath(path);
            var page = Visible(await PagesAsync(ct), reader)
                .FirstOrDefault(x => string.Equals(x.Path, wanted, StringComparison.OrdinalIgnoreCase));
            return page == null ? null : View(page);
        }

        public async Task<IReadOnlyList<KbHit>> SearchAsync(KbReader reader, string query, int top = 10, CancellationToken ct = default)
        {
            var terms = KbSearch.Terms(query);
            if (terms.Count == 0)
            {
                return Array.Empty<KbHit>();
            }

            return Visible(await PagesAsync(ct), reader)
                .Select(page => (page, score: KbSearch.Score(page, terms)))
                .Where(x => x.score > 0)
                .OrderByDescending(x => x.score).ThenBy(x => x.page.Path)
                .Take(Math.Clamp(top, 1, 50))
                .Select(x => new KbHit(x.page.Path, x.page.Title, x.page.Audience, x.score, KbSearch.Snippet(x.page.Markdown, terms)))
                .ToList();
        }

        // ---- Rights -----------------------------------------------------------

        public async Task<bool> CanApproveAsync(HelpDeskActor actor, CancellationToken ct = default)
        {
            if (actor.IsSuperUser)
            {
                return true;
            }

            if (actor.RoleIds.Count == 0)
            {
                return false;
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            var roles = actor.RoleIds.ToList();
            return await context.AdefHelpDeskAiRole.AnyAsync(x => x.CanApproveKb && roles.Contains(x.RoleId), ct);
        }

        // ---- Validation -------------------------------------------------------

        /// <summary>Folders separated by "/", no leading or trailing slash, single spaces.</summary>
        public static string NormalizePath(string? path)
        {
            var parts = (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join("/", parts);
        }

        /// <summary>
        /// A site address is an exact origin, such as https://site.example, with no path
        /// or wildcard. http is allowed for localhost only. Null when empty; throws when invalid.
        /// </summary>
        public static string? NormalizeOrigin(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            value = value.Trim();

            if (value.Contains('*') || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                throw new FormatException("The site address must look like https://site.example, with no path or wildcard.");
            }

            bool local = uri.IsLoopback || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && local))
            {
                throw new FormatException("The site address must start with https:// (http:// is allowed for localhost only).");
            }

            if (uri.AbsolutePath.Trim('/').Length > 0 || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new FormatException("The site address must not contain a path. Example: https://site.example");
            }

            return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        }

        private static string? Validate(KbEdit edit, out string path)
        {
            path = NormalizePath(edit.Path);

            if (path.Length == 0 || path.Length > 400)
            {
                return "Enter a path of up to 400 characters, such as Sync/Reset-sync.";
            }

            if (path.IndexOfAny(new[] { '[', ']', '|', '#', '\n', '\r' }) >= 0)
            {
                return "The path cannot contain [ ] | or #.";
            }

            if (string.IsNullOrWhiteSpace(edit.Title) || edit.Title.Trim().Length > 200)
            {
                return "Enter a title of up to 200 characters.";
            }

            if ((edit.Aliases ?? "").Length > 1000 || (edit.Tags ?? "").Length > 1000)
            {
                return "Aliases and tags can each be up to 1,000 characters.";
            }

            return null;
        }

        private static Task RaiseVersionAsync(ADefHelpDeskContext context, CancellationToken ct) =>
            context.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_KbState SET Version = Version + 1", ct);

        // ---- Save -------------------------------------------------------------

        public async Task<KbSaveResult> SaveAsync(HelpDeskActor actor, KbEdit edit, byte[]? expectedRowVer, CancellationToken ct = default)
        {
            if (!await CanApproveAsync(actor, ct))
            {
                return new KbSaveResult(KbSaveStatus.NotAllowed, null, null, "You are not allowed to change knowledgebase pages.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);
            var result = await SaveCoreAsync(context, actor, edit, expectedRowVer, null, ct);

            if (result.Ok)
            {
                await transaction.CommitAsync(ct);
            }

            return result;
        }

        /// <summary>Saves inside the caller's transaction. Rights were checked by the caller.</summary>
        private static async Task<KbSaveResult> SaveCoreAsync(ADefHelpDeskContext context, HelpDeskActor actor, KbEdit edit,
            byte[]? expectedRowVer, int? proposalId, CancellationToken ct)
        {
            string? problem = Validate(edit, out string path);
            if (problem != null)
            {
                return new KbSaveResult(KbSaveStatus.Invalid, null, null, problem);
            }

            string markdown = edit.Markdown ?? "";
            if (Encoding.UTF8.GetByteCount(markdown) > MaxPageBytes)
            {
                return new KbSaveResult(KbSaveStatus.TooLarge, null, null, "The page is larger than 256 KB. Split it into several pages.");
            }

            string? origin = null;
            if (actor.IsSuperUser)
            {
                try
                {
                    origin = NormalizeOrigin(edit.ScreenHelpOrigin);
                }
                catch (FormatException ex)
                {
                    return new KbSaveResult(KbSaveStatus.Invalid, null, null, ex.Message);
                }
            }

            AdefHelpDeskKbPage? page;

            if (edit.PageId is int pageId)
            {
                page = await context.AdefHelpDeskKbPage.FirstOrDefaultAsync(x => x.PageId == pageId && !x.IsDeleted, ct);
                if (page == null)
                {
                    return new KbSaveResult(KbSaveStatus.NotFound, null, null, "The page no longer exists.");
                }

                if (expectedRowVer == null || !page.RowVer.SequenceEqual(expectedRowVer))
                {
                    return new KbSaveResult(KbSaveStatus.Conflict, page.PageId, page.RowVer, "Someone else changed this page. Reload it and make your change again.");
                }

                // Every save keeps what the page was before
                int next = (await context.AdefHelpDeskKbPageVersion.Where(x => x.PageId == page.PageId).MaxAsync(x => (int?)x.VersionNumber, ct) ?? 0) + 1;
                context.AdefHelpDeskKbPageVersion.Add(new AdefHelpDeskKbPageVersion
                {
                    PageId = page.PageId,
                    VersionNumber = next,
                    Title = page.Title,
                    Audience = page.Audience,
                    ScreenHelpOrigin = page.ScreenHelpOrigin,
                    Markdown = page.Markdown,
                    ChangedByUserId = actor.UserId,
                    ChangedUtc = DateTime.UtcNow,
                    ProposalId = proposalId,
                });
            }
            else
            {
                page = new AdefHelpDeskKbPage();
                context.AdefHelpDeskKbPage.Add(page);
            }

            if (await context.AdefHelpDeskKbPage.AnyAsync(x => x.Path == path && !x.IsDeleted && x.PageId != page.PageId, ct))
            {
                return new KbSaveResult(KbSaveStatus.PathExists, null, null, $"A page with the path \"{path}\" already exists.");
            }

            page.Path = path;
            page.Title = edit.Title.Trim();
            page.Aliases = (edit.Aliases ?? "").Trim();
            page.Tags = (edit.Tags ?? "").Trim();
            page.Audience = KbAudience.Normalize(edit.Audience);
            page.RoleId = edit.RoleId > 0 ? edit.RoleId : null;
            page.Markdown = markdown;
            page.UpdatedByUserId = actor.UserId;
            page.UpdatedUtc = DateTime.UtcNow;

            // Only superusers can list a site. For anyone else the current address is kept.
            if (actor.IsSuperUser)
            {
                page.ScreenHelpOrigin = origin;
            }

            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new KbSaveResult(KbSaveStatus.Conflict, page.PageId, null, "Someone else changed this page. Reload it and make your change again.");
            }
            catch (DbUpdateException)
            {
                return new KbSaveResult(KbSaveStatus.PathExists, null, null, $"A page with the path \"{path}\" already exists.");
            }

            await RaiseVersionAsync(context, ct);
            return new KbSaveResult(KbSaveStatus.Saved, page.PageId, page.RowVer, null);
        }

        public async Task<KbSaveResult> DeleteAsync(HelpDeskActor actor, int pageId, byte[] expectedRowVer, CancellationToken ct = default)
        {
            if (!await CanApproveAsync(actor, ct))
            {
                return new KbSaveResult(KbSaveStatus.NotAllowed, null, null, "You are not allowed to delete knowledgebase pages.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            var page = await context.AdefHelpDeskKbPage.FirstOrDefaultAsync(x => x.PageId == pageId && !x.IsDeleted, ct);
            if (page == null)
            {
                return new KbSaveResult(KbSaveStatus.NotFound, null, null, "The page no longer exists.");
            }

            if (!page.RowVer.SequenceEqual(expectedRowVer))
            {
                return new KbSaveResult(KbSaveStatus.Conflict, page.PageId, page.RowVer, "Someone else changed this page. Reload it first.");
            }

            page.IsDeleted = true;
            page.UpdatedByUserId = actor.UserId;
            page.UpdatedUtc = DateTime.UtcNow;

            try
            {
                await context.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new KbSaveResult(KbSaveStatus.Conflict, page.PageId, null, "Someone else changed this page. Reload it first.");
            }

            await RaiseVersionAsync(context, ct);
            await transaction.CommitAsync(ct);
            return new KbSaveResult(KbSaveStatus.Saved, page.PageId, page.RowVer, null);
        }

        // ---- History ----------------------------------------------------------

        public async Task<IReadOnlyList<KbVersion>> ListVersionsAsync(HelpDeskActor actor, int pageId, CancellationToken ct = default)
        {
            if (!actor.IsStaff)
            {
                return Array.Empty<KbVersion>();
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            return await context.AdefHelpDeskKbPageVersion.AsNoTracking()
                .Where(x => x.PageId == pageId).OrderByDescending(x => x.VersionNumber)
                .Select(x => new KbVersion(x.PageId, x.VersionNumber, x.Title, x.Audience, x.ScreenHelpOrigin, x.Markdown, x.ChangedByUserId, x.ChangedUtc, x.ProposalId))
                .ToListAsync(ct);
        }

        public async Task<KbSaveResult> RestoreAsync(HelpDeskActor actor, int pageId, int versionNumber, byte[] expectedRowVer, CancellationToken ct = default)
        {
            if (!await CanApproveAsync(actor, ct))
            {
                return new KbSaveResult(KbSaveStatus.NotAllowed, null, null, "You are not allowed to change knowledgebase pages.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            var page = await context.AdefHelpDeskKbPage.AsNoTracking().FirstOrDefaultAsync(x => x.PageId == pageId && !x.IsDeleted, ct);
            var old = await context.AdefHelpDeskKbPageVersion.AsNoTracking().FirstOrDefaultAsync(x => x.PageId == pageId && x.VersionNumber == versionNumber, ct);

            if (page == null || old == null)
            {
                return new KbSaveResult(KbSaveStatus.NotFound, null, null, "That version no longer exists.");
            }

            // Restoring saves the old version as a new one. A site address in the old
            // version comes back only for a superuser (SaveCoreAsync keeps the current one otherwise).
            var edit = new KbEdit(page.PageId, page.Path, old.Title, page.Aliases, page.Tags, old.Audience, page.RoleId, old.ScreenHelpOrigin, old.Markdown);
            var result = await SaveCoreAsync(context, actor, edit, expectedRowVer, null, ct);

            if (result.Ok)
            {
                await transaction.CommitAsync(ct);
            }

            return result;
        }

        // ---- Proposals --------------------------------------------------------

        public async Task<int> ProposeAsync(HelpDeskActor actor, KbProposalDraft draft, CancellationToken ct = default)
        {
            if (!actor.IsStaff)
            {
                throw new UnauthorizedAccessException("Only staff can propose knowledgebase changes.");
            }

            string kind = draft.Kind switch
            {
                KbProposalKind.EditPage => KbProposalKind.EditPage,
                KbProposalKind.ProcessNote => KbProposalKind.ProcessNote,
                _ => KbProposalKind.NewPage,
            };

            await using var context = await _db.CreateDbContextAsync(ct);
            byte[]? baseRowVer = null;
            int? pageId = null;
            string path = NormalizePath(draft.Path);

            if (kind == KbProposalKind.EditPage)
            {
                var page = draft.PageId is int id
                    ? await context.AdefHelpDeskKbPage.AsNoTracking().FirstOrDefaultAsync(x => x.PageId == id && !x.IsDeleted, ct)
                    : await context.AdefHelpDeskKbPage.AsNoTracking().FirstOrDefaultAsync(x => x.Path == path && !x.IsDeleted, ct);

                if (page == null)
                {
                    // The page to edit is gone: propose it as a new page instead
                    kind = KbProposalKind.NewPage;
                }
                else
                {
                    pageId = page.PageId;
                    baseRowVer = page.RowVer;
                    path = page.Path;
                }
            }

            string markdown = draft.Markdown ?? "";
            if (Encoding.UTF8.GetByteCount(markdown) > MaxPageBytes)
            {
                throw new InvalidOperationException("The proposed page is larger than 256 KB.");
            }

            var row = new AdefHelpDeskKbProposal
            {
                Kind = kind,
                PageId = pageId,
                BasePageRowVer = baseRowVer,
                Path = Cut(path, 400),
                Title = Cut(string.IsNullOrWhiteSpace(draft.Title) ? path : draft.Title.Trim(), 200),
                Audience = KbAudience.Normalize(draft.Audience),
                Markdown = markdown,
                Reason = Cut(draft.Reason ?? "", 2000),
                TaskId = draft.TaskId,
                State = KbProposalState.Pending,
                CreatedUtc = DateTime.UtcNow,
            };

            context.AdefHelpDeskKbProposal.Add(row);
            await context.SaveChangesAsync(ct);
            return row.ProposalId;
        }

        public async Task<IReadOnlyList<KbProposalView>> ListProposalsAsync(HelpDeskActor actor, string state, CancellationToken ct = default)
        {
            if (!actor.IsStaff)
            {
                return Array.Empty<KbProposalView>();
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            var rows = await context.AdefHelpDeskKbProposal.AsNoTracking()
                .Where(x => x.State == state).OrderByDescending(x => x.ProposalId).Take(500).ToListAsync(ct);

            var pageIds = rows.Where(x => x.PageId.HasValue).Select(x => x.PageId!.Value).Distinct().ToList();
            var pages = await context.AdefHelpDeskKbPage.AsNoTracking().Where(x => pageIds.Contains(x.PageId)).ToListAsync(ct);

            return rows.Select(x =>
            {
                var page = pages.FirstOrDefault(p => p.PageId == x.PageId);
                bool changed = x.Kind == KbProposalKind.EditPage
                    && (page == null || page.IsDeleted || x.BasePageRowVer == null || !page.RowVer.SequenceEqual(x.BasePageRowVer));
                return new KbProposalView(x.ProposalId, x.Kind, x.PageId, x.Path, x.Title, x.Audience, x.Markdown, x.Reason,
                    x.TaskId, x.State, x.CreatedUtc, page?.Markdown, page?.Title, changed);
            }).ToList();
        }

        public async Task<KbSaveResult> ApplyAsync(HelpDeskActor actor, int proposalId, KbEdit? edited, CancellationToken ct = default)
        {
            if (!await CanApproveAsync(actor, ct))
            {
                return new KbSaveResult(KbSaveStatus.NotAllowed, null, null, "You are not allowed to apply knowledgebase changes.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            await using var transaction = await context.Database.BeginTransactionAsync(ct);

            var proposal = await context.AdefHelpDeskKbProposal.FirstOrDefaultAsync(x => x.ProposalId == proposalId, ct);
            if (proposal == null || proposal.State != KbProposalState.Pending)
            {
                return new KbSaveResult(KbSaveStatus.NotFound, null, null, "This proposal was already decided.");
            }

            KbSaveResult result;

            if (proposal.Kind == KbProposalKind.ProcessNote)
            {
                // A note about a process. Nothing in the knowledgebase changes.
                result = new KbSaveResult(KbSaveStatus.Saved, null, null, null);
            }
            else if (proposal.Kind == KbProposalKind.EditPage)
            {
                var page = await context.AdefHelpDeskKbPage.AsNoTracking().FirstOrDefaultAsync(x => x.PageId == proposal.PageId && !x.IsDeleted, ct);

                // The page changed after the proposal was written: the proposal is stale
                if (page == null || proposal.BasePageRowVer == null || !page.RowVer.SequenceEqual(proposal.BasePageRowVer))
                {
                    proposal.State = KbProposalState.Stale;
                    proposal.DecidedByUserId = actor.UserId;
                    await context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return new KbSaveResult(KbSaveStatus.Conflict, proposal.PageId, null, "The page changed after this proposal was written. The proposal was marked stale and the page was not changed.");
                }

                // A proposal never carries a site address; the page keeps its own
                var edit = new KbEdit(page.PageId, page.Path,
                    edited?.Title ?? proposal.Title, edited?.Aliases ?? page.Aliases, edited?.Tags ?? page.Tags,
                    edited?.Audience ?? proposal.Audience, edited?.RoleId ?? page.RoleId, page.ScreenHelpOrigin,
                    edited?.Markdown ?? proposal.Markdown);
                result = await SaveCoreAsync(context, actor, edit, page.RowVer, proposal.ProposalId, ct);
            }
            else
            {
                var edit = new KbEdit(null, edited?.Path ?? proposal.Path, edited?.Title ?? proposal.Title,
                    edited?.Aliases ?? "", edited?.Tags ?? "", edited?.Audience ?? proposal.Audience, edited?.RoleId,
                    null, edited?.Markdown ?? proposal.Markdown);
                result = await SaveCoreAsync(context, actor, edit, null, proposal.ProposalId, ct);
            }

            if (!result.Ok)
            {
                return result;
            }

            proposal.State = KbProposalState.Applied;
            proposal.DecidedByUserId = actor.UserId;
            proposal.PageId ??= result.PageId;
            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }

        public async Task<bool> RejectAsync(HelpDeskActor actor, int proposalId, CancellationToken ct = default)
        {
            if (!await CanApproveAsync(actor, ct))
            {
                throw new UnauthorizedAccessException("You are not allowed to reject knowledgebase changes.");
            }

            await using var context = await _db.CreateDbContextAsync(ct);
            return await context.AdefHelpDeskKbProposal
                .Where(x => x.ProposalId == proposalId && x.State == KbProposalState.Pending)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(p => p.State, KbProposalState.Rejected)
                    .SetProperty(p => p.DecidedByUserId, actor.UserId), ct) > 0;
        }

        private static string Cut(string value, int max) => value.Length <= max ? value : value.Substring(0, max);
    }

    /// <summary>
    /// Scored keyword search: title 10, alias 6, tag 4, path 3, body up to 5, per term.
    /// Text is split on punctuation as well as spaces, and common English words are dropped.
    /// </summary>
    public static class KbSearch
    {
        private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "do", "does", "for", "from", "has", "have", "how",
            "i", "if", "in", "is", "it", "its", "me", "my", "not", "of", "on", "or", "our", "so", "that", "the", "their",
            "then", "there", "this", "to", "was", "we", "what", "when", "where", "which", "who", "why", "will", "with", "you", "your",
        };

        public static List<string> Terms(string? text)
        {
            var terms = new List<string>();
            var word = new StringBuilder();

            void Flush()
            {
                if (word.Length > 0)
                {
                    string term = word.ToString().ToLowerInvariant();
                    if (term.Length > 1 && !StopWords.Contains(term) && !terms.Contains(term))
                    {
                        terms.Add(term);
                    }
                    word.Clear();
                }
            }

            foreach (char c in text ?? "")
            {
                if (char.IsLetterOrDigit(c))
                {
                    word.Append(c);
                }
                else
                {
                    Flush();
                }
            }

            Flush();
            return terms.Count > 30 ? terms.GetRange(0, 30) : terms;
        }

        private static bool Has(string? text, string term) =>
            !string.IsNullOrEmpty(text) && text.Contains(term, StringComparison.OrdinalIgnoreCase);

        private static int Count(string text, string term)
        {
            int count = 0;
            int at = 0;
            while ((at = text.IndexOf(term, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                count++;
                at += term.Length;
                if (count >= 5)
                {
                    break;
                }
            }
            return count;
        }

        public static double Score(AdefHelpDeskKbPage page, IReadOnlyList<string> terms)
        {
            double score = 0;

            foreach (string term in terms)
            {
                if (Has(page.Title, term)) score += 10;
                if (Has(page.Aliases, term)) score += 6;
                if (Has(page.Tags, term)) score += 4;
                if (Has(page.Path, term)) score += 3;
                score += Count(page.Markdown ?? "", term);
            }

            return score;
        }

        public static string Snippet(string? markdown, IReadOnlyList<string> terms)
        {
            string text = (markdown ?? "").ReplaceLineEndings(" ");
            if (text.Length <= 240)
            {
                return text;
            }

            int at = terms.Select(t => text.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
            int start = Math.Max(0, at - 80);
            int length = Math.Min(240, text.Length - start);
            return (start > 0 ? "..." : "") + text.Substring(start, length) + (start + length < text.Length ? "..." : "");
        }
    }
}
