# ADefHelpDesk
[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FADefWebserver%2FADefHelpDesk%2Fmain%2Fazuredeploy.json) 

#### [Installing ADefHelpdesk on Microsoft Azure (Deploy To Azure Button Method)](https://adefhelpdesk.com/ViewBlogPost/5)

## [ADefHelpDesk.com ](https://ADefHelpDesk.com) / [Documentation](https://www.adefwebserver.com/ADefHelpDeskDocumentation/)

## Running locally

The solution uses [Aspire](https://aspire.dev) to run the web app together with a SQL Server container and the Azurite storage emulator. You need the .NET 11 SDK, the [Aspire CLI](https://aspire.dev/get-started/install-cli/) and Docker Desktop (or Podman).

```
aspire start --apphost AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj
```

Open the `web` resource from the Aspire dashboard. On first run the install wizard creates the database tables and the administrator account. Data is kept in the `adefhelpdesk-sql-data` Docker volume.

Open the `web` resource from the Aspire dashboard. Logs are kept in Azure Table Storage; locally that is the Azurite emulator, which Aspire starts for you (data in the `adefhelpdesk-storage-data` volume).

### Local test accounts

When the app runs in the **Development** environment (as it does under Aspire) and `DevTestAccounts:Enabled` is `true` in `appsettings.Development.json`, three accounts are created after the install or upgrade finishes, so that a developer or an AI coding agent can sign in on the normal sign-in page and test every screen:

| Account | Who |
| --- | --- |
| `admin@adefhelpdesk.test` | Super Administrator |
| `staff@adefhelpdesk.test` | Staff, member of the role "Desktop Support" (created if missing) |
| `customer@adefhelpdesk.test` | Customer |

The passwords are in `appsettings.Development.json`. Existing accounts are never changed. Nothing is created in any other environment, whatever the setting says. To stop it, set `DevTestAccounts:Enabled` to `false`; to remove the accounts, delete them in **User Manager**.

## Version 6

### Log storage is required

From version 6, all logs live in **Azure Table Storage**. The SQL database holds none. You need storage to install or to upgrade:

| Where you run | What to use |
|---|---|
| Azure, with the Deploy to Azure button | Nothing to do: the template creates a storage account and sets `ConnectionStrings:LogTables`. |
| Your own server | An Azure Storage account, or [Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite), the free emulator. Start Azurite with `docker run -d -p 10002:10002 -v azurite:/data mcr.microsoft.com/azure-storage/azurite azurite-table --tableHost 0.0.0.0 -l /data`, then enter `UseDevelopmentStorage=true` in the wizard. |
| Locally with Aspire | Nothing to do. |

The connection can come from host configuration (`ConnectionStrings:LogTables`, in which case the wizard does not ask) or be typed into the wizard, which saves it in the database. Several sites can share one storage account by giving each a different `LogTablePrefix` (letters and digits).

### Upgrading from version 5

1. **Back up the database.** The last step of the upgrade deletes the two SQL log tables and cannot be undone.
2. Deploy version 6 and open the site. Until the upgrade is finished, pages show "Upgrade in progress" and the APIs answer 503. Sign in as a Super Administrator.
3. Enter the log storage connection and check the **time zone of the existing log times**. Old log times were saved in the server's local time without a zone; if the server's time zone was changed over the years, older times will be off by that difference.
4. The wizard adds the new tables, then copies the logs in blocks. You can close the page: the copy continues from where it stopped when a Super Administrator next opens the site. Two people cannot run it at once.
5. When every row has been copied and counted, tick the backup box. The wizard then drops the SQL log tables.

If you edited `SystemFiles/PrivacyStatement.txt`, keep a copy before you upgrade: the file is replaced.

### Breaking changes

| What | Before | From version 6 |
|---|---|---|
| `POST api/V1/SystemLogs`: `searchString` | A LINQ expression | Plain text to find in the message |
| `POST api/V1/SystemLogs`: new optional fields | none | `fromUtc`, `toUtc`, `logType`, `continuation` |
| `POST api/V1/SystemLogs`: `pageNumber` | Any page | Honoured up to row 5,000; pass the returned `continuation` beyond that |
| `POST api/V1/SystemLogs`: `totalRows` | Exact | `-1`, meaning unknown |
| `POST api/V1/SystemLogs`: `LogID` | The row id | The old id for rows moved from SQL, `0` for new rows |
| Upgrade-package upload (`api/UploadUpgrader`) | A live endpoint | Removed. Upgrade by deploying a new version. |
| Attachments | The blob container allowed public reads | The container is private. Files are downloaded through the app only. |
| Azure App Service plans | Free and Shared were offered | Basic or higher, with Always On, because email and logs are handled in the background |

### Next Generation App mode (optional)

A Super Administrator can turn this on under **Administration, Next Generation App**. A signed-in customer then sees one box, "How can we help you today?", and an AI answers from the knowledgebase. A ticket is always created. If the answer solves it, the ticket is closed; if not, it goes to the right team, staff tell the AI the answer in the ticket's **AI** tab, and approve the email and any new help page. With the mode off, the ticket form works as before.

Before the mode can be turned on you need: an AI connection that passed **Test** (OpenAI, Azure OpenAI or Anthropic), one catch-all role with a member, SMTP settings, the site's public address, and working log storage. Add knowledgebase pages first: the AI answers only from pages marked **Customer**.

The AI key can be kept out of the database by setting `Ai:ApiKey` in host configuration.

**Another service that speaks the OpenAI API:** choose the provider **OpenAI** and fill in **Endpoint (optional)** with the service's https address. This was tested with Google Gemini (`https://generativelanguage.googleapis.com/v1beta/openai/`): the help desk sends back the extra data Gemini attaches to each tool call, which Gemini requires.

### MCP

Customers and staff can use the help desk from AI tools that support MCP, with a personal access token (**Access Tokens** in the menu). Each endpoint has its own switch: `/mcp/customer` and `/mcp/admin`. Tools that can only sign in with OAuth cannot connect.

### Screen help on another website

With the customer's recorded consent, the AI can point at and operate pages, only on sites listed in the knowledgebase. To list a site, a Super Administrator creates a **Customer** page that explains how to use the site and enters the site's address (exact origin, such as `https://shop.example.com`) on that page.

The owner of the site then:

1. Adds one line to the site's pages:

   ```html
   <script src="https://<your-help-desk>/js/screen-help-client.js" defer></script>
   ```

2. Marks the controls the AI may see and use with `data-ai-id`, for example `<a href="/orders" data-ai-id="orders-link">Orders</a>` or `<input name="city" data-ai-id="city-field">`. Do not mark password fields or buttons that submit, save or delete.
3. If the site has a Content Security Policy, allows the help desk's address in `script-src` and `connect-src`.

Nothing happens on the site until a customer allows help in the chat and opens the site from the link the chat shows. Taking the site's address off its knowledgebase page stops any running session at once.

If the help desk runs behind a proxy, set `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks` so that the customer's own IP address is recorded with a consent, not the proxy's.

### Tests

```
dotnet test
```

The tests need Docker: they start SQL Server and Azurite containers. No test calls a real AI provider.

## Also see: [More Powerful than AI RAG: Building Lightweight Knowledge Graphs](https://blazorhelpwebsite.com/ViewBlogPost/20086)

![image](https://github.com/user-attachments/assets/7a4e606c-e4cd-4d3a-8a67-1bf670a67b0d)

