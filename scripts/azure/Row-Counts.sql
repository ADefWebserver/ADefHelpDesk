-- The counts of the backup manifest. Works on versions 5 and 6 (version 6 has no SQL log tables). Read-only.
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += CASE WHEN @sql = N'' THEN N'' ELSE N' UNION ALL ' END
    + N'SELECT ''' + n.Name + N''' AS Name, ' + CASE WHEN OBJECT_ID(n.TableName) IS NULL THEN N'CAST(0 AS bigint)' ELSE N'(SELECT COUNT_BIG(*) FROM ' + n.TableName + N')' END + N' AS Rows'
FROM (VALUES
    (N'users', N'dbo.ADefHelpDesk_Users'), (N'signInAccounts', N'dbo.AspNetUsers'), (N'roles', N'dbo.ADefHelpDesk_Roles'),
    (N'tasks', N'dbo.ADefHelpDesk_Tasks'), (N'taskDetails', N'dbo.ADefHelpDesk_TaskDetails'), (N'attachments', N'dbo.ADefHelpDesk_Attachments'),
    (N'log', N'dbo.ADefHelpDesk_Log'), (N'systemLog', N'dbo.ADefHelpDesk_SystemLog')) AS n(Name, TableName);
EXEC sp_executesql @sql;
