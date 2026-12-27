# Data dictionary

What each table in the SQL database holds, for people who write reports or work on the code. All names start with `ADefHelpDesk_`, which is left out here. To change data, use the site or the [API](Integrations.md), so that emails, logs and checks still happen.

The columns are defined in [`Models/DataContext`](../ADefHelpDeskWebApp/Models/DataContext), and the scripts that create them are in [`SQLScripts`](../ADefHelpDeskWebApp/SQLScripts).

## Tickets

| Table | What it holds | Good to know |
| --- | --- | --- |
| Tasks | One row for each ticket | `Description` is the title. `AssignedRoleID` points to Roles, and `RequesterUserID` to Users. For a visitor without an account, `RequesterUserID` is -1 and the name and email address are in the row. |
| TaskDetails | Comments and work items | `DetailType` tells them apart. `Comment - Visible` is the only type customers can see, and `Work` has a start and stop time. |
| Attachments | Files added to a TaskDetails row | `FileName` is the unique name in storage, and `OriginalFileName` is the name people see |
| Categories | The tags | `ParentCategoryID` nests them. `RequestorVisible` and `Selectable` are the two boxes on the **Tags** page. |
| TaskCategories | Which tags a ticket has | |
| TaskAssociations | Links between tickets | Not used yet |
| LastSearch | The last search of each user on **Existing Tickets** | |

## People and settings

| Table | What it holds | Good to know |
| --- | --- | --- |
| Users | Help desk accounts | `IsSuperUser` marks Super Administrators. Sign-in details are in the ASP.NET Core Identity tables, whose names start with `AspNet`. |
| Roles | The teams that receive tickets | |
| UserRoles | Who is in which role | |
| ApiSecurity | Accounts that can call the API | The password is stored as a hash |
| ApiSecurityPermission | The methods each API account may call | |
| Settings | Settings, by name and value | Some values are secrets, such as the email password. Keep them out of reports. |
| Version | The version of the database | The upgrade wizard uses it |
| RIAUsers | Nothing in current versions | Replaced by ApiSecurity |

## AI, knowledgebase and MCP

| Table | What it holds |
| --- | --- |
| AiTicket | The state of a ticket that started with the AI: `Chatting`, `Solved`, `TimedOut` or `Escalated` |
| AiTicketDetail | Who wrote each message, and whether it belongs to the customer or the staff conversation |
| AiDraft | Emails the AI wrote for staff to check |
| AiRole | What each role tells the AI: its description, and whether it is the catch-all role |
| AiUsage | How many AI replies each customer used on each day |
| AiScreenSession, AiScreenCommand | Screen help sessions, and the steps in them |
| KbPage | The knowledgebase pages. `Audience` is `Customer` or `Internal`. |
| KbPageVersion | Older versions of each page |
| KbProposal | Suggested changes to pages, with their state |
| KbState | A counter that shows when the pages have changed |
| McpToken | Access tokens for AI apps, stored as a hash |
| Outbox | Emails waiting to be sent, sent or failed |

## Logs

Logs are not in the SQL database. Since version 6 they are in [Azure Table Storage](Configuration.md#log-storage). The old Log and SystemLog tables are removed at the end of the upgrade.
