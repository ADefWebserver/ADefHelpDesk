# Upgrading to version 6

For sites that already run ADefHelpDesk 5. New sites don't need this page.

Version 6 needs [log storage](Configuration.md#log-storage) before you start.

## Upgrading from version 5

1. **Back up the database.** The last step of the upgrade deletes the two SQL log tables and cannot be undone.
2. Deploy version 6 and open the site. Until the upgrade is finished, pages show "Upgrade in progress" and the APIs answer 503. Sign in as a Super Administrator.
3. Enter the log storage connection and check the **time zone of the existing log times**. Old log times were saved in the server's local time without a zone; if the server's time zone was changed over the years, older times will be off by that difference.
4. The wizard adds the new tables, then copies the logs in blocks. You can close the page: the copy continues from where it stopped when a Super Administrator next opens the site. Two people cannot run it at once.
5. When every row has been copied and counted, tick the backup box. The wizard then drops the SQL log tables.

If you edited `SystemFiles/PrivacyStatement.txt`, keep a copy before you upgrade: the file is replaced.

## Upgrading on Azure

An Azure App Service site needs a few more steps. The scripts in [scripts/azure](../scripts/azure) do them for you, and the [Azure playbook](Azure-Playbook.md) shows how. By hand:

1. **Connection string.** Look under **Environment variables, Connection strings** of the App Service. If `DefaultConnection` is not there, it is in `appsettings.json` on the site, and deploying version 6 replaces that file. Add it in App Service first, with the type **SQLAzure**. It then wins over the file, also in later versions.
2. **Log storage.** Create a storage account and add its connection string as `LogTables`, type **Custom**. The wizard then does not ask for it.
3. **Stop the site**, so that nothing changes any more. Then back up all of these: the database, the folder `site/wwwroot`, the App Service configuration, and the container `adefhelpdesk-files` if attachments are in Azure Storage. Note the .NET version.
4. **Runtime.** Set the .NET version to **.NET 11**.
5. **Deploy without cleaning the folder** (`az webapp deploy --type zip --clean false`). Version 5 kept uploads in `wwwroot\Files`, inside the deployed folder. A site made with the **Deploy to Azure** button is linked to a GitHub branch and refuses such a package. Update it with **Sync** in the **Deployment Center** instead; on a small plan the build can take more than 10 minutes.
6. **Edited texts.** Deploying replaces every file in `SystemFiles`. Put back your own email texts and `TermsOfUse.txt`. Do not put back `PrivacyStatement.txt`: it was rewritten for version 6, so add your changes to the new text.
7. Start the site and follow the steps above from step 2.

**Going back to version 5** means putting back everything from step 3 together: stop the site, set the old .NET version, empty `site/wwwroot` and restore its files, restore the database, start. Tickets created after the backup are lost. If you upgrade again later, first set the app setting `LogTablePrefix` to a new value, for example `Up20270105`. Otherwise the wizard finds the log rows of the first attempt and does not finish.

To see which version answers, open two addresses of your site:

| `/js/screen-help-client.js` | `/api/V1/GetCurrentVersion` | Meaning |
|---|---|---|
| 404 | 401 | Version 5 |
| 200 | 503 | Version 6, install or upgrade not finished, or no database |
| 200 | 401 | Version 6, ready |

## Breaking changes

| What | Before | From version 6 |
|---|---|---|
| `POST api/V1/SystemLogs`: `searchString` | A LINQ expression | Plain text to find in the message |
| `POST api/V1/SystemLogs`: new optional fields | none | `fromUtc`, `toUtc`, `logType`, `continuation` |
| `POST api/V1/SystemLogs`: `pageNumber` | Any page | Honoured up to row 5,000; pass the returned `continuation` beyond that |
| `POST api/V1/SystemLogs`: `totalRows` | Exact | `-1`, meaning unknown |
| `POST api/V1/SystemLogs`: `LogID` | The row id | The old id for rows moved from SQL, `0` for new rows |
| Upgrade-package upload (`api/UploadUpgrader`) | A live endpoint | Removed. Upgrade by deploying a new version. |
| Attachments | The blob container allowed public reads | The container is private. Files are downloaded through the app only. |
| `api/V1/GetAuthToken` | GET with the password in the address | POST with `userName`, `password` and `applicationGUID` as JSON; a wrong password answers 401. GET still works but is deprecated. Switch it off with `ExternalApi:AllowGetAuthToken` = `false`. |
| API tokens | Valid for 24 hours, whatever happened to the account | Valid for 1 hour. They stop at once when the account is deactivated or loses the permission. |
| API account passwords | Shown on the page, 5 characters or more | Stored as a hash and never shown. New ones need 16 characters. Existing passwords keep working, but upper and lower case now matter. |
| `POST api/V1/UpdateUser`, `CreateUser` | Could set roles, and change a Super Administrator | Roles are ignored, and a Super Administrator cannot be changed. The user is found by `userId`; `userName` is ignored. |
| `POST api/V1/SearchUsers`, `GetUser` | Returned `password`, `riapassword` and `verificationCode` | These fields are empty |
| Passwords and sign-in | No lockout | New passwords need 12 characters. Five wrong passwords lock the account for 10 minutes, and an IP address can try 20 sign-ins a minute. |
| Verified registration | The emailed code was never asked for | The code is asked for at the first sign-in |
| Attachments of type `.htm` and `.html` | Allowed | Refused. Files chosen on a ticket page can be up to 10 MB. |
| Tickets and comments by visitors who are not signed in | No limit | 5 tickets and 20 comments an hour, per IP address and per recipient or ticket (`AnonymousLimits:TicketsPerHour`, `AnonymousLimits:CommentsPerHour`; `0` means no limit). The email to the visitor has only the ticket number and link. |
| Default folder for uploads | `wwwroot\Files` | `App_Data\Files`, for new sites. Existing sites keep their folder, but `/Files/...` addresses answer 404. |
| MCP administrator tokens | One kind | Tools for users, roles, settings, API accounts and system files need a new token made for **Administrator and management tools** |
| Azure App Service plans | Free and Shared were offered | Basic or higher, with Always On, because email and logs are handled in the background |
