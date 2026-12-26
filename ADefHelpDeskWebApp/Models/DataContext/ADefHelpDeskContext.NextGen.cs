using Microsoft.EntityFrameworkCore;

namespace AdefHelpDeskBase.Models.DataContext
{
    // Hand-written mappings for the tables added in 05.90.00.
    public partial class ADefHelpDeskContext
    {
        public virtual DbSet<AdefHelpDeskAiRole> AdefHelpDeskAiRole { get; set; }
        public virtual DbSet<AdefHelpDeskAiTicket> AdefHelpDeskAiTicket { get; set; }
        public virtual DbSet<AdefHelpDeskAiTicketDetail> AdefHelpDeskAiTicketDetail { get; set; }
        public virtual DbSet<AdefHelpDeskAiUsage> AdefHelpDeskAiUsage { get; set; }
        public virtual DbSet<AdefHelpDeskAiDraft> AdefHelpDeskAiDraft { get; set; }
        public virtual DbSet<AdefHelpDeskOutbox> AdefHelpDeskOutbox { get; set; }
        public virtual DbSet<AdefHelpDeskKbPage> AdefHelpDeskKbPage { get; set; }
        public virtual DbSet<AdefHelpDeskKbState> AdefHelpDeskKbState { get; set; }
        public virtual DbSet<AdefHelpDeskKbPageVersion> AdefHelpDeskKbPageVersion { get; set; }
        public virtual DbSet<AdefHelpDeskKbProposal> AdefHelpDeskKbProposal { get; set; }
        public virtual DbSet<AdefHelpDeskMcpToken> AdefHelpDeskMcpToken { get; set; }
        public virtual DbSet<AdefHelpDeskAiScreenSession> AdefHelpDeskAiScreenSession { get; set; }
        public virtual DbSet<AdefHelpDeskAiScreenCommand> AdefHelpDeskAiScreenCommand { get; set; }

        partial void OnModelCreatingPartial(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AdefHelpDeskAiRole>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiRole");
                entity.HasKey(e => e.RoleId);
                entity.Property(e => e.RoleId).HasColumnName("RoleID").ValueGeneratedNever();
                entity.Property(e => e.TicketDescription).IsRequired();
                entity.Property(e => e.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<AdefHelpDeskAiTicket>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiTicket");
                entity.HasKey(e => e.TaskId);
                entity.Property(e => e.TaskId).HasColumnName("TaskID").ValueGeneratedNever();
                entity.Property(e => e.State).IsRequired().HasMaxLength(20);
                entity.Property(e => e.RoutingReason).HasMaxLength(1000);
                entity.Property(e => e.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<AdefHelpDeskAiTicketDetail>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiTicketDetail");
                entity.HasKey(e => e.DetailId);
                entity.Property(e => e.DetailId).HasColumnName("DetailID").ValueGeneratedNever();
            });

            modelBuilder.Entity<AdefHelpDeskAiUsage>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiUsage");
                entity.HasKey(e => new { e.UserId, e.UsageDate });
                entity.Property(e => e.UserId).HasColumnName("UserID");
                entity.Property(e => e.UsageDate).HasColumnType("date");
            });

            modelBuilder.Entity<AdefHelpDeskAiDraft>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiDraft");
                entity.HasKey(e => e.DraftId);
                entity.Property(e => e.DraftId).HasColumnName("DraftID");
                entity.Property(e => e.TaskId).HasColumnName("TaskID");
                entity.Property(e => e.Subject).IsRequired().HasMaxLength(200);
                entity.Property(e => e.BodyMarkdown).IsRequired();
                entity.Property(e => e.State).IsRequired().HasMaxLength(20);
                entity.Property(e => e.CreatedByUserId).HasColumnName("CreatedByUserID");
                entity.Property(e => e.ApprovedByUserId).HasColumnName("ApprovedByUserID");
                entity.Property(e => e.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<AdefHelpDeskOutbox>(entity =>
            {
                entity.ToTable("ADefHelpDesk_Outbox");
                entity.HasKey(e => e.OutboxId);
                entity.Property(e => e.OutboxId).HasColumnName("OutboxID");
                entity.Property(e => e.TaskId).HasColumnName("TaskID");
                entity.Property(e => e.DedupeKey).IsRequired().HasMaxLength(100);
                entity.Property(e => e.ToEmail).IsRequired().HasMaxLength(350);
                entity.Property(e => e.ToName).IsRequired().HasMaxLength(350);
                entity.Property(e => e.FromName).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Subject).IsRequired().HasMaxLength(200);
                entity.Property(e => e.BodyHtml).IsRequired();
                entity.Property(e => e.State).IsRequired().HasMaxLength(20);
                entity.Property(e => e.LastError).HasMaxLength(1000);
            });

            modelBuilder.Entity<AdefHelpDeskKbPage>(entity =>
            {
                entity.ToTable("ADefHelpDesk_KbPage");
                entity.HasKey(e => e.PageId);
                entity.Property(e => e.PageId).HasColumnName("PageID");
                entity.Property(e => e.Path).IsRequired().HasMaxLength(400);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Aliases).IsRequired().HasMaxLength(1000);
                entity.Property(e => e.Tags).IsRequired().HasMaxLength(1000);
                entity.Property(e => e.Audience).IsRequired().HasMaxLength(10);
                entity.Property(e => e.RoleId).HasColumnName("RoleID");
                entity.Property(e => e.ScreenHelpOrigin).HasMaxLength(300);
                entity.Property(e => e.Markdown).IsRequired();
                entity.Property(e => e.UpdatedByUserId).HasColumnName("UpdatedByUserID");
                entity.Property(e => e.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<AdefHelpDeskKbState>(entity =>
            {
                entity.ToTable("ADefHelpDesk_KbState");
                entity.HasKey(e => e.StateId);
                entity.Property(e => e.StateId).HasColumnName("StateID").ValueGeneratedNever();
            });

            modelBuilder.Entity<AdefHelpDeskKbPageVersion>(entity =>
            {
                entity.ToTable("ADefHelpDesk_KbPageVersion");
                entity.HasKey(e => new { e.PageId, e.VersionNumber });
                entity.Property(e => e.PageId).HasColumnName("PageID");
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Audience).IsRequired().HasMaxLength(10);
                entity.Property(e => e.ScreenHelpOrigin).HasMaxLength(300);
                entity.Property(e => e.Markdown).IsRequired();
                entity.Property(e => e.ChangedByUserId).HasColumnName("ChangedByUserID");
                entity.Property(e => e.ProposalId).HasColumnName("ProposalID");
            });

            modelBuilder.Entity<AdefHelpDeskKbProposal>(entity =>
            {
                entity.ToTable("ADefHelpDesk_KbProposal");
                entity.HasKey(e => e.ProposalId);
                entity.Property(e => e.ProposalId).HasColumnName("ProposalID");
                entity.Property(e => e.Kind).IsRequired().HasMaxLength(20);
                entity.Property(e => e.PageId).HasColumnName("PageID");
                entity.Property(e => e.BasePageRowVer).HasColumnType("binary(8)");
                entity.Property(e => e.Path).IsRequired().HasMaxLength(400);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Audience).IsRequired().HasMaxLength(10);
                entity.Property(e => e.Markdown).IsRequired();
                entity.Property(e => e.Reason).IsRequired().HasMaxLength(2000);
                entity.Property(e => e.TaskId).HasColumnName("TaskID");
                entity.Property(e => e.State).IsRequired().HasMaxLength(20);
                entity.Property(e => e.DecidedByUserId).HasColumnName("DecidedByUserID");
            });

            modelBuilder.Entity<AdefHelpDeskMcpToken>(entity =>
            {
                entity.ToTable("ADefHelpDesk_McpToken");
                entity.HasKey(e => e.TokenId);
                entity.Property(e => e.TokenId).HasColumnName("TokenID");
                entity.Property(e => e.UserId).HasColumnName("UserID");
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Scope).IsRequired().HasMaxLength(10);
                entity.Property(e => e.TokenHash).IsRequired().HasColumnType("binary(32)");
                entity.Property(e => e.Prefix).IsRequired().HasMaxLength(16);
            });

            modelBuilder.Entity<AdefHelpDeskAiScreenSession>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiScreenSession");
                entity.HasKey(e => e.SessionId);
                entity.Property(e => e.SessionId).HasColumnName("SessionID");
                entity.Property(e => e.TaskId).HasColumnName("TaskID");
                entity.Property(e => e.UserId).HasColumnName("UserID");
                entity.Property(e => e.SiteOrigin).IsRequired().HasMaxLength(300);
                entity.Property(e => e.CodeHash).HasColumnType("binary(32)");
                entity.Property(e => e.TokenHash).HasColumnType("binary(32)");
                entity.Property(e => e.RowVer).IsRowVersion();
            });

            modelBuilder.Entity<AdefHelpDeskAiScreenCommand>(entity =>
            {
                entity.ToTable("ADefHelpDesk_AiScreenCommand");
                entity.HasKey(e => e.CommandId);
                entity.Property(e => e.CommandId).HasColumnName("CommandID");
                entity.Property(e => e.SessionId).HasColumnName("SessionID");
                entity.Property(e => e.Tool).IsRequired().HasMaxLength(30);
                entity.Property(e => e.ArgumentsJson).IsRequired();
            });
        }
    }
}
