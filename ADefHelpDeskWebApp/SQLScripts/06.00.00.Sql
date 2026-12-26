/** 06.00.00: logs now live in Azure Table Storage. The upgrade wizard runs this **/
/** only after every log row was copied and checked. It cannot be undone. **/
SET XACT_ABORT ON
BEGIN TRAN

IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_Log]') AND type in (N'U'))
BEGIN
	DROP TABLE [dbo].[ADefHelpDesk_Log]
END

IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ADefHelpDesk_SystemLog]') AND type in (N'U'))
BEGIN
	DROP TABLE [dbo].[ADefHelpDesk_SystemLog]
END

/** Update Version **/
DELETE FROM ADefHelpDesk_Version
INSERT INTO ADefHelpDesk_Version(VersionNumber) VALUES (N'06.00.00')

COMMIT
