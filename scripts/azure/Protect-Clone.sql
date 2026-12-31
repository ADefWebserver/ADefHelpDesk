-- Makes a copy of a help desk database harmless: no real addresses, no live storage for attachments or logs, no mail server, no AI key, no social sign-in.
-- Parameters: @mailbox, @domain (the owner's address in two parts), @storage (the copy's own storage account, for attachments and logs), @siteUrl.
-- Running it twice changes nothing.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

UPDATE ADefHelpDesk_Users SET Email = @mailbox + '+u' + CAST(UserID AS nvarchar(20)) + '@' + @domain;

WITH Accounts AS (SELECT Id, ROW_NUMBER() OVER (ORDER BY Id) AS N FROM AspNetUsers)
UPDATE a SET Email = v.Address, NormalizedEmail = UPPER(v.Address)
FROM AspNetUsers a
JOIN Accounts n ON n.Id = a.Id
OUTER APPLY (SELECT TOP 1 u.Email FROM ADefHelpDesk_Users u WHERE u.Username = a.UserName ORDER BY u.UserID) m
CROSS APPLY (SELECT ISNULL(m.Email, @mailbox + '+a' + CAST(n.N AS nvarchar(20)) + '@' + @domain) AS Address) v
WHERE NULLIF(LTRIM(RTRIM(a.Email)), '') IS NOT NULL;

UPDATE ADefHelpDesk_Tasks SET RequesterEmail = @mailbox + '+t' + CAST(TaskID AS nvarchar(20)) + '@' + @domain
WHERE NULLIF(LTRIM(RTRIM(RequesterEmail)), '') IS NOT NULL;

IF OBJECT_ID('dbo.ADefHelpDesk_Outbox') IS NOT NULL
    EXEC ('DELETE FROM dbo.ADefHelpDesk_Outbox WHERE State = ''Pending''');

UPDATE ADefHelpDesk_Settings SET SettingValue = '[TEST CLONE] ' + SettingValue
WHERE SettingName = 'ApplicationName' AND LEFT(SettingValue, 12) <> '[TEST CLONE]';
UPDATE ADefHelpDesk_Settings SET SettingValue = @storage WHERE SettingName IN ('AzureStorageConnection', 'LogStorageConnection');
-- The test email goes to the from-address, which no other rule covers. The owner enters a mail server for the tests
UPDATE ADefHelpDesk_Settings SET SettingValue = '' WHERE SettingName IN ('SMTPServer', 'SMTPUserName', 'SMTPPassword', 'Ai:ApiKey');
UPDATE ADefHelpDesk_Settings SET SettingValue = @mailbox + '+from@' + @domain WHERE SettingName = 'SMTPFromEmail';
UPDATE ADefHelpDesk_Settings SET SettingValue = @siteUrl WHERE SettingName = 'NextGen:PublicBaseUrl';
UPDATE ADefHelpDesk_Settings SET SettingValue = ''
WHERE SettingName IN ('Authentication:Google:ClientId', 'Authentication:Google:ClientSecret', 'Authentication:Microsoft:ClientId', 'Authentication:Microsoft:ClientSecret');

COMMIT;
