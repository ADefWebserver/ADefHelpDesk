/** 05.90.00: tables, settings and search for version 6. Only adds. Safe to run again. **/
/** The SQL log tables are still here after this script. 06.00.00 drops them, after the logs were copied. **/
SET XACT_ABORT ON
BEGIN TRAN

/** Settings can now hold long values **/
IF EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_Settings]') AND name = N'SettingValue' AND max_length <> -1)
BEGIN
	ALTER TABLE [dbo].[ADefHelpDesk_Settings] ALTER COLUMN [SettingValue] [nvarchar](max) NOT NULL
END

/** New settings, each added only if missing **/
INSERT INTO ADefHelpDesk_Settings(PortalID, SettingName, SettingValue)
SELECT 0, v.SettingName, v.SettingValue
FROM (VALUES
	(N'NextGen:Enabled', N'False'),
	(N'NextGen:AiName', N'AI Assistant'),
	(N'NextGen:AnswerNewTickets', N'True'),
	(N'NextGen:SuggestOnComments', N'Off'),
	(N'NextGen:KnowledgebaseEnabled', N'True'),
	(N'NextGen:PublicBaseUrl', N''),
	(N'NextGen:IdleCloseHours', N'24'),
	(N'NextGen:DailyTurnsPerCustomer', N'40'),
	(N'NextGen:InsightsEnabled', N'False'),
	(N'Ai:Provider', N''),
	(N'Ai:Model', N''),
	(N'Ai:Endpoint', N''),
	(N'Ai:ApiKey', N''),
	(N'Ai:TestedFingerprint', N''),
	(N'Mcp:CustomerEnabled', N'False'),
	(N'Mcp:AdminEnabled', N'False'),
	(N'Mcp:ScreenHelpEnabled', N'False'),
	(N'Mcp:WebMcpEnabled', N'False'),
	(N'LogStorageConnection', N''),
	(N'Upgrade:LogTimeZone', N''),
	(N'Upgrade:LogCheckpoint', N''),
	(N'Worker:LastInsightsUtc', N'')
) v(SettingName, SettingValue)
WHERE NOT EXISTS (SELECT 1 FROM ADefHelpDesk_Settings s WHERE s.SettingName = v.SettingName)

/** Role descriptions and permissions **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiRole]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiRole](
	[RoleID] [int] NOT NULL,
	[TicketDescription] [nvarchar](max) NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiRole_TicketDescription] DEFAULT (N''),
	[IsCatchAll] [bit] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiRole_IsCatchAll] DEFAULT (0),
	[SuggestOnComments] [bit] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiRole_SuggestOnComments] DEFAULT (0),
	[CanApproveKb] [bit] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiRole_CanApproveKb] DEFAULT (0),
	[RowVer] [rowversion] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiRole] PRIMARY KEY CLUSTERED ([RoleID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiRole_Roles] FOREIGN KEY ([RoleID]) REFERENCES [dbo].[ADefHelpDesk_Roles] ([ID]) ON DELETE CASCADE
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_AiRole_CatchAll] ON [dbo].[ADefHelpDesk_AiRole] ([IsCatchAll]) WHERE [IsCatchAll] = 1
END

/** The AI state of a ticket **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiTicket]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiTicket](
	[TaskID] [int] NOT NULL,
	[State] [nvarchar](20) NOT NULL,
	[CustomerTurns] [int] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiTicket_CustomerTurns] DEFAULT (0),
	[FailedTurns] [int] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiTicket_FailedTurns] DEFAULT (0),
	[HasAnswer] [bit] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiTicket_HasAnswer] DEFAULT (0),
	[LastActivityUtc] [datetime2] NOT NULL,
	[BusyUntilUtc] [datetime2] NULL,
	[RoutingReason] [nvarchar](1000) NULL,
	[StaffSummary] [nvarchar](max) NULL,
	[PendingAiLogJson] [nvarchar](max) NULL,
	[RowVer] [rowversion] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiTicket] PRIMARY KEY CLUSTERED ([TaskID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiTicket_Tasks] FOREIGN KEY ([TaskID]) REFERENCES [dbo].[ADefHelpDesk_Tasks] ([TaskID]) ON DELETE CASCADE
)
CREATE NONCLUSTERED INDEX [IX_ADefHelpDesk_AiTicket_State] ON [dbo].[ADefHelpDesk_AiTicket] ([State], [LastActivityUtc])
END

/** Who wrote a conversation message, and in which thread **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiTicketDetail]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiTicketDetail](
	[DetailID] [int] NOT NULL,
	[Author] [tinyint] NOT NULL,
	[Thread] [tinyint] NOT NULL,
	[ClientMessageId] [uniqueidentifier] NULL,
	[SourcesJson] [nvarchar](max) NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiTicketDetail] PRIMARY KEY CLUSTERED ([DetailID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiTicketDetail_TaskDetails] FOREIGN KEY ([DetailID]) REFERENCES [dbo].[ADefHelpDesk_TaskDetails] ([DetailID]) ON DELETE CASCADE
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_AiTicketDetail_ClientMessageId] ON [dbo].[ADefHelpDesk_AiTicketDetail] ([ClientMessageId]) WHERE [ClientMessageId] IS NOT NULL
END

/** AI turns used by a customer on a UTC day **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiUsage]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiUsage](
	[UserID] [int] NOT NULL,
	[UsageDate] [date] NOT NULL,
	[Turns] [int] NOT NULL CONSTRAINT [DF_ADefHelpDesk_AiUsage_Turns] DEFAULT (0),
 CONSTRAINT [PK_ADefHelpDesk_AiUsage] PRIMARY KEY CLUSTERED ([UserID] ASC, [UsageDate] ASC)
)
END

/** Email drafts written by the AI for staff to approve **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiDraft]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiDraft](
	[DraftID] [int] IDENTITY(1,1) NOT NULL,
	[TaskID] [int] NOT NULL,
	[Subject] [nvarchar](200) NOT NULL,
	[BodyMarkdown] [nvarchar](max) NOT NULL,
	[SendAs] [tinyint] NOT NULL,
	[State] [nvarchar](20) NOT NULL,
	[CreatedByUserID] [int] NOT NULL,
	[ApprovedByUserID] [int] NULL,
	[CreatedUtc] [datetime2] NOT NULL,
	[RowVer] [rowversion] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiDraft] PRIMARY KEY CLUSTERED ([DraftID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiDraft_Tasks] FOREIGN KEY ([TaskID]) REFERENCES [dbo].[ADefHelpDesk_Tasks] ([TaskID]) ON DELETE CASCADE
)
CREATE NONCLUSTERED INDEX [IX_ADefHelpDesk_AiDraft_TaskID] ON [dbo].[ADefHelpDesk_AiDraft] ([TaskID])
END

/** Email waiting to be sent by the background worker **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_Outbox]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_Outbox](
	[OutboxID] [bigint] IDENTITY(1,1) NOT NULL,
	[TaskID] [int] NULL,
	[DedupeKey] [nvarchar](100) NOT NULL,
	[ToEmail] [nvarchar](350) NOT NULL,
	[ToName] [nvarchar](350) NOT NULL,
	[FromName] [nvarchar](100) NOT NULL,
	[Subject] [nvarchar](200) NOT NULL,
	[BodyHtml] [nvarchar](max) NOT NULL,
	[State] [nvarchar](20) NOT NULL,
	[Attempts] [int] NOT NULL CONSTRAINT [DF_ADefHelpDesk_Outbox_Attempts] DEFAULT (0),
	[NextAttemptUtc] [datetime2] NOT NULL,
	[LockedUntilUtc] [datetime2] NULL,
	[LastError] [nvarchar](1000) NULL,
 CONSTRAINT [PK_ADefHelpDesk_Outbox] PRIMARY KEY CLUSTERED ([OutboxID] ASC)
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_Outbox_DedupeKey] ON [dbo].[ADefHelpDesk_Outbox] ([DedupeKey])
CREATE NONCLUSTERED INDEX [IX_ADefHelpDesk_Outbox_State] ON [dbo].[ADefHelpDesk_Outbox] ([State], [NextAttemptUtc])
END

/** Knowledgebase pages **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_KbPage]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_KbPage](
	[PageID] [int] IDENTITY(1,1) NOT NULL,
	[Path] [nvarchar](400) NOT NULL,
	[Title] [nvarchar](200) NOT NULL,
	[Aliases] [nvarchar](1000) NOT NULL CONSTRAINT [DF_ADefHelpDesk_KbPage_Aliases] DEFAULT (N''),
	[Tags] [nvarchar](1000) NOT NULL CONSTRAINT [DF_ADefHelpDesk_KbPage_Tags] DEFAULT (N''),
	[Audience] [nvarchar](10) NOT NULL,
	[RoleID] [int] NULL,
	[ScreenHelpOrigin] [nvarchar](300) NULL,
	[Markdown] [nvarchar](max) NOT NULL,
	[IsDeleted] [bit] NOT NULL CONSTRAINT [DF_ADefHelpDesk_KbPage_IsDeleted] DEFAULT (0),
	[UpdatedByUserID] [int] NOT NULL,
	[UpdatedUtc] [datetime2] NOT NULL,
	[RowVer] [rowversion] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_KbPage] PRIMARY KEY CLUSTERED ([PageID] ASC)
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_KbPage_Path] ON [dbo].[ADefHelpDesk_KbPage] ([Path]) WHERE [IsDeleted] = 0
END

/** One row. Raised with every page change, so every server knows to reload. **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_KbState]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_KbState](
	[StateID] [int] NOT NULL CONSTRAINT [DF_ADefHelpDesk_KbState_StateID] DEFAULT (1),
	[Version] [bigint] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_KbState] PRIMARY KEY CLUSTERED ([StateID] ASC),
 CONSTRAINT [CK_ADefHelpDesk_KbState_OneRow] CHECK ([StateID] = 1)
)
INSERT INTO [dbo].[ADefHelpDesk_KbState] ([StateID], [Version]) VALUES (1, 1)
END

/** What a page was before each change **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_KbPageVersion]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_KbPageVersion](
	[PageID] [int] NOT NULL,
	[VersionNumber] [int] NOT NULL,
	[Title] [nvarchar](200) NOT NULL,
	[Audience] [nvarchar](10) NOT NULL,
	[ScreenHelpOrigin] [nvarchar](300) NULL,
	[Markdown] [nvarchar](max) NOT NULL,
	[ChangedByUserID] [int] NOT NULL,
	[ChangedUtc] [datetime2] NOT NULL,
	[ProposalID] [int] NULL,
 CONSTRAINT [PK_ADefHelpDesk_KbPageVersion] PRIMARY KEY CLUSTERED ([PageID] ASC, [VersionNumber] ASC),
 CONSTRAINT [FK_ADefHelpDesk_KbPageVersion_KbPage] FOREIGN KEY ([PageID]) REFERENCES [dbo].[ADefHelpDesk_KbPage] ([PageID]) ON DELETE CASCADE
)
END

/** Page changes waiting for approval **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_KbProposal]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_KbProposal](
	[ProposalID] [int] IDENTITY(1,1) NOT NULL,
	[Kind] [nvarchar](20) NOT NULL,
	[PageID] [int] NULL,
	[BasePageRowVer] [binary](8) NULL,
	[Path] [nvarchar](400) NOT NULL,
	[Title] [nvarchar](200) NOT NULL,
	[Audience] [nvarchar](10) NOT NULL,
	[Markdown] [nvarchar](max) NOT NULL,
	[Reason] [nvarchar](2000) NOT NULL,
	[TaskID] [int] NULL,
	[State] [nvarchar](20) NOT NULL,
	[DecidedByUserID] [int] NULL,
	[CreatedUtc] [datetime2] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_KbProposal] PRIMARY KEY CLUSTERED ([ProposalID] ASC)
)
CREATE NONCLUSTERED INDEX [IX_ADefHelpDesk_KbProposal_State] ON [dbo].[ADefHelpDesk_KbProposal] ([State])
END

/** Personal access tokens for MCP. Deleted with their user. **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_McpToken]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_McpToken](
	[TokenID] [int] IDENTITY(1,1) NOT NULL,
	[UserID] [int] NOT NULL,
	[Name] [nvarchar](100) NOT NULL,
	[Scope] [nvarchar](10) NOT NULL,
	[TokenHash] [binary](32) NOT NULL,
	[Prefix] [nvarchar](16) NOT NULL,
	[ExpiresUtc] [datetime2] NOT NULL,
	[LastUsedUtc] [datetime2] NULL,
	[RevokedUtc] [datetime2] NULL,
 CONSTRAINT [PK_ADefHelpDesk_McpToken] PRIMARY KEY CLUSTERED ([TokenID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_McpToken_Users] FOREIGN KEY ([UserID]) REFERENCES [dbo].[ADefHelpDesk_Users] ([UserID]) ON DELETE CASCADE
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_McpToken_TokenHash] ON [dbo].[ADefHelpDesk_McpToken] ([TokenHash])
END

/** A customer's permission for the AI to help on one site **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiScreenSession]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiScreenSession](
	[SessionID] [int] IDENTITY(1,1) NOT NULL,
	[TaskID] [int] NOT NULL,
	[UserID] [int] NOT NULL,
	[SiteOrigin] [nvarchar](300) NOT NULL,
	[CodeHash] [binary](32) NULL,
	[CodeExpiresUtc] [datetime2] NULL,
	[TokenHash] [binary](32) NULL,
	[UntilUtc] [datetime2] NOT NULL,
	[EndedUtc] [datetime2] NULL,
	[RowVer] [rowversion] NOT NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiScreenSession] PRIMARY KEY CLUSTERED ([SessionID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiScreenSession_Tasks] FOREIGN KEY ([TaskID]) REFERENCES [dbo].[ADefHelpDesk_Tasks] ([TaskID]) ON DELETE CASCADE
)
CREATE UNIQUE NONCLUSTERED INDEX [UX_ADefHelpDesk_AiScreenSession_Open] ON [dbo].[ADefHelpDesk_AiScreenSession] ([TaskID]) WHERE [EndedUtc] IS NULL
END

/** Page tool commands for another listed site. Deleted when the session ends. **/
IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_AiScreenCommand]') AND type in (N'U'))
BEGIN
CREATE TABLE [dbo].[ADefHelpDesk_AiScreenCommand](
	[CommandID] [bigint] IDENTITY(1,1) NOT NULL,
	[SessionID] [int] NOT NULL,
	[Tool] [nvarchar](30) NOT NULL,
	[ArgumentsJson] [nvarchar](max) NOT NULL,
	[ResultJson] [nvarchar](max) NULL,
	[CreatedUtc] [datetime2] NOT NULL,
	[CompletedUtc] [datetime2] NULL,
 CONSTRAINT [PK_ADefHelpDesk_AiScreenCommand] PRIMARY KEY CLUSTERED ([CommandID] ASC),
 CONSTRAINT [FK_ADefHelpDesk_AiScreenCommand_Session] FOREIGN KEY ([SessionID]) REFERENCES [dbo].[ADefHelpDesk_AiScreenSession] ([SessionID]) ON DELETE CASCADE
)
CREATE NONCLUSTERED INDEX [IX_ADefHelpDesk_AiScreenCommand_Session] ON [dbo].[ADefHelpDesk_AiScreenCommand] ([SessionID], [CompletedUtc])
END

/** Ticket search: no SQL is built from the caller's values any more. **/
/** New last parameter @paramMyRolesUserId: above 0 returns tickets whose role that user is in, **/
/** plus unassigned ones that the AI is not still answering. **/
EXEC(N'
ALTER PROCEDURE [dbo].[spSearchTasks]
(
	@paramIsAdmin [int],
	@paramUserId [int],
	@paramSearchText [nvarchar] (1000),
	@paramStatus [nvarchar] (100),
	@paramPriority [nvarchar] (100),
	@paramCreatedDate [nvarchar] (100),
	@paramDueDate [nvarchar] (100),
	@paramAssignedRoleId [int],
	@paramSelectedTreeNodes [nvarchar] (MAX),
	@paramSortOrder [nvarchar] (100),
	@paramSortField [nvarchar] (100),
	@paramRowsPerPage [int],
	@paramPageNumber [int],
	@paramTotalCount [int] OUTPUT,
	@paramMyRolesUserId [int] = 0
)
AS
BEGIN
	SET NOCOUNT ON

	DECLARE @SearchText nvarchar(1000) = ISNULL(@paramSearchText, N'''')
	DECLARE @Status nvarchar(100) = ISNULL(@paramStatus, N'''')
	DECLARE @Priority nvarchar(100) = ISNULL(@paramPriority, N'''')
	DECLARE @Nodes nvarchar(max) = REPLACE(ISNULL(@paramSelectedTreeNodes, N''''), N'' '', N'''')
	DECLARE @Created datetime = TRY_CONVERT(datetime, NULLIF(@paramCreatedDate, N''''), 102)
	DECLARE @Due datetime = TRY_CONVERT(datetime, NULLIF(@paramDueDate, N''''), 102)
	DECLARE @Desc bit = CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(@paramSortOrder, N'''')))) = N''desc'' THEN 1 ELSE 0 END
	DECLARE @RowsPerPage int = CASE WHEN ISNULL(@paramRowsPerPage, 0) < 1 THEN 1 ELSE @paramRowsPerPage END
	DECLARE @PageNumber int = CASE WHEN ISNULL(@paramPageNumber, 0) < 1 THEN 1 ELSE @paramPageNumber END

	IF (@Status = N''ALL'') SET @Status = N''''
	IF (@Priority = N''ALL'') SET @Priority = N''''

	-- The sort column comes from this list only. The table name in front is optional.
	DECLARE @Field nvarchar(100) = LOWER(LTRIM(RTRIM(ISNULL(@paramSortField, N''''))))
	IF (CHARINDEX(N''.'', @Field) > 0) SET @Field = RIGHT(@Field, CHARINDEX(N''.'', REVERSE(@Field)) - 1)
	IF (@Field = N''assignedrolename'') SET @Field = N''assignedroleid''
	IF (@Field NOT IN (N''taskid'', N''status'', N''priority'', N''duedate'', N''createddate'', N''description'', N''assignedroleid'', N''requestername'')) SET @Field = N''taskid''

	DECLARE @Matches TABLE (TaskID int NOT NULL PRIMARY KEY)

	INSERT INTO @Matches (TaskID)
	SELECT t.TaskID
	FROM ADefHelpDesk_Tasks t
	WHERE (t.Description LIKE N''%'' + @SearchText + N''%'' OR CAST(t.TaskID AS nvarchar(20)) = @SearchText)
	  AND (@paramIsAdmin <> 0 OR t.RequesterUserID = @paramUserId)
	  AND (@Nodes = N'''' OR EXISTS (
			SELECT 1 FROM ADefHelpDesk_TaskCategories c
			WHERE c.TaskID = t.TaskID
			  AND N'','' + @Nodes + N'','' LIKE N''%,'' + CAST(c.CategoryID AS nvarchar(12)) + N'',%''))
	  AND (@Status = N'''' OR t.Status = @Status)
	  AND (@Priority = N'''' OR t.Priority = @Priority)
	  AND (ISNULL(@paramAssignedRoleId, 0) = 0 OR t.AssignedRoleID = @paramAssignedRoleId)
	  AND (@Created IS NULL OR t.CreatedDate >= @Created)
	  AND (@Due IS NULL OR t.DueDate >= @Due)
	  AND (ISNULL(@paramMyRolesUserId, 0) <= 0
			OR t.AssignedRoleID IN (SELECT ur.RoleID FROM ADefHelpDesk_UserRoles ur WHERE ur.UserID = @paramMyRolesUserId)
			OR (t.AssignedRoleID < 1 AND NOT EXISTS (
				SELECT 1 FROM ADefHelpDesk_AiTicket a WHERE a.TaskID = t.TaskID AND a.State = N''Chatting'')))

	SET @paramTotalCount = (SELECT COUNT(*) FROM @Matches)

	SELECT t.*
	FROM ADefHelpDesk_Tasks t
	INNER JOIN @Matches m ON m.TaskID = t.TaskID
	ORDER BY
		CASE WHEN @Desc = 0 AND @Field = N''taskid'' THEN t.TaskID END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''taskid'' THEN t.TaskID END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''status'' THEN t.Status END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''status'' THEN t.Status END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''priority'' THEN t.Priority END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''priority'' THEN t.Priority END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''duedate'' THEN t.DueDate END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''duedate'' THEN t.DueDate END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''createddate'' THEN t.CreatedDate END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''createddate'' THEN t.CreatedDate END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''description'' THEN t.Description END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''description'' THEN t.Description END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''assignedroleid'' THEN t.AssignedRoleID END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''assignedroleid'' THEN t.AssignedRoleID END DESC,
		CASE WHEN @Desc = 0 AND @Field = N''requestername'' THEN t.RequesterName END ASC,
		CASE WHEN @Desc = 1 AND @Field = N''requestername'' THEN t.RequesterName END DESC,
		t.TaskID ASC
	OFFSET @RowsPerPage * (@PageNumber - 1) ROWS
	FETCH NEXT @RowsPerPage ROWS ONLY
END
')

/** Update Version **/
DELETE FROM ADefHelpDesk_Version
INSERT INTO ADefHelpDesk_Version(VersionNumber) VALUES (N'05.90.00')

COMMIT
