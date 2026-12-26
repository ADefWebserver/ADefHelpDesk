using System;

// Entities for the tables added in 05.90.00 (Next Generation App).
// New data lives in these side tables; no column was added to an existing table.
namespace AdefHelpDeskBase.Models.DataContext
{
    /// <summary>Plain-language description and AI permissions of a role.</summary>
    public class AdefHelpDeskAiRole
    {
        public int RoleId { get; set; }
        public string TicketDescription { get; set; } = "";
        public bool IsCatchAll { get; set; }
        public bool SuggestOnComments { get; set; }
        public bool CanApproveKb { get; set; }
        public byte[] RowVer { get; set; }
    }

    /// <summary>The AI state of a ticket. Tickets without a row are ordinary tickets.</summary>
    public class AdefHelpDeskAiTicket
    {
        public int TaskId { get; set; }
        /// <summary>Chatting, Solved, TimedOut or Escalated.</summary>
        public string State { get; set; }
        public int CustomerTurns { get; set; }
        public int FailedTurns { get; set; }
        public bool HasAnswer { get; set; }
        public DateTime LastActivityUtc { get; set; }
        public DateTime? BusyUntilUtc { get; set; }
        public string RoutingReason { get; set; }
        public string StaffSummary { get; set; }
        /// <summary>AI log rows that could not be written to log storage yet. The worker empties it.</summary>
        public string PendingAiLogJson { get; set; }
        public byte[] RowVer { get; set; }
    }

    /// <summary>Who wrote a conversation message (a TaskDetails row), and in which thread.</summary>
    public class AdefHelpDeskAiTicketDetail
    {
        public int DetailId { get; set; }
        /// <summary>1 customer, 2 AI, 3 staff.</summary>
        public byte Author { get; set; }
        /// <summary>1 customer thread, 2 staff thread.</summary>
        public byte Thread { get; set; }
        public Guid? ClientMessageId { get; set; }
        public string SourcesJson { get; set; }
    }

    public class AdefHelpDeskAiUsage
    {
        public int UserId { get; set; }
        public DateTime UsageDate { get; set; }
        public int Turns { get; set; }
    }

    public class AdefHelpDeskAiDraft
    {
        public int DraftId { get; set; }
        public int TaskId { get; set; }
        public string Subject { get; set; }
        public string BodyMarkdown { get; set; }
        /// <summary>1 as the AI, 2 as the staff member.</summary>
        public byte SendAs { get; set; }
        /// <summary>Draft, Approved or Discarded.</summary>
        public string State { get; set; }
        public int CreatedByUserId { get; set; }
        public int? ApprovedByUserId { get; set; }
        public DateTime CreatedUtc { get; set; }
        public byte[] RowVer { get; set; }
    }

    public class AdefHelpDeskOutbox
    {
        public long OutboxId { get; set; }
        public int? TaskId { get; set; }
        public string DedupeKey { get; set; }
        public string ToEmail { get; set; }
        public string ToName { get; set; }
        public string FromName { get; set; }
        public string Subject { get; set; }
        public string BodyHtml { get; set; }
        /// <summary>Pending, Sent or Failed.</summary>
        public string State { get; set; }
        public int Attempts { get; set; }
        public DateTime NextAttemptUtc { get; set; }
        public DateTime? LockedUntilUtc { get; set; }
        public string LastError { get; set; }
    }

    public class AdefHelpDeskKbPage
    {
        public int PageId { get; set; }
        public string Path { get; set; }
        public string Title { get; set; }
        public string Aliases { get; set; } = "";
        public string Tags { get; set; } = "";
        /// <summary>Internal or Customer.</summary>
        public string Audience { get; set; }
        public int? RoleId { get; set; }
        public string ScreenHelpOrigin { get; set; }
        public string Markdown { get; set; }
        public bool IsDeleted { get; set; }
        public int UpdatedByUserId { get; set; }
        public DateTime UpdatedUtc { get; set; }
        public byte[] RowVer { get; set; }
    }

    public class AdefHelpDeskKbState
    {
        public int StateId { get; set; }
        public long Version { get; set; }
    }

    public class AdefHelpDeskKbPageVersion
    {
        public int PageId { get; set; }
        public int VersionNumber { get; set; }
        public string Title { get; set; }
        public string Audience { get; set; }
        public string ScreenHelpOrigin { get; set; }
        public string Markdown { get; set; }
        public int ChangedByUserId { get; set; }
        public DateTime ChangedUtc { get; set; }
        public int? ProposalId { get; set; }
    }

    public class AdefHelpDeskKbProposal
    {
        public int ProposalId { get; set; }
        /// <summary>NewPage, EditPage or ProcessNote.</summary>
        public string Kind { get; set; }
        public int? PageId { get; set; }
        public byte[] BasePageRowVer { get; set; }
        public string Path { get; set; }
        public string Title { get; set; }
        public string Audience { get; set; }
        public string Markdown { get; set; }
        public string Reason { get; set; }
        public int? TaskId { get; set; }
        /// <summary>Pending, Applied, Rejected or Stale.</summary>
        public string State { get; set; }
        public int? DecidedByUserId { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    public class AdefHelpDeskMcpToken
    {
        public int TokenId { get; set; }
        public int UserId { get; set; }
        public string Name { get; set; }
        /// <summary>customer or admin.</summary>
        public string Scope { get; set; }
        public byte[] TokenHash { get; set; }
        public string Prefix { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public DateTime? LastUsedUtc { get; set; }
        public DateTime? RevokedUtc { get; set; }
    }

    public class AdefHelpDeskAiScreenSession
    {
        public int SessionId { get; set; }
        public int TaskId { get; set; }
        public int UserId { get; set; }
        public string SiteOrigin { get; set; }
        public byte[] CodeHash { get; set; }
        public DateTime? CodeExpiresUtc { get; set; }
        public byte[] TokenHash { get; set; }
        public DateTime UntilUtc { get; set; }
        public DateTime? EndedUtc { get; set; }
        public byte[] RowVer { get; set; }
    }

    public class AdefHelpDeskAiScreenCommand
    {
        public long CommandId { get; set; }
        public int SessionId { get; set; }
        public string Tool { get; set; }
        public string ArgumentsJson { get; set; }
        public string ResultJson { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }
    }
}
