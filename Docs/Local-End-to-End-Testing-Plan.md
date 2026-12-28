# Local End-to-End Testing Plan

An AI agent tests the whole help desk on a developer's computer: it creates users, signs in as each of them in a real browser, and works through tickets the old way (forms) and the new way (AI chat).

| | |
|---|---|
| Status | The bugs of section 9 are fixed (tasks 7 to 14). The test site, the endpoint and the playbook are not built yet. Two runs were done on 2026-12-28 without them, on a temporary site. |
| Applies to | ADefHelpDesk 6 (`06.00.00`), .NET 11, Aspire 17 |
| Reader | A developer or an AI agent who has not seen the discussion behind it |
| Notation | A claim about existing code links to the file that shows it, or is marked **(assumed)** |

## 1. Summary

Three things get built, then two scenario sets are run.

1. **A test site.** One switch on the existing Aspire AppHost starts a separate, empty copy of the help desk with its own database, log storage and mail catcher. The developer's own database, logs and mail settings are never touched, and uploads go to a folder of their own (step P4).
2. **A way to create users.** A local-only endpoint creates any number of test users with roles. The agent then signs in on the normal sign-in page. There is still no sign-in shortcut.
3. **A playbook.** One document tells an agent how to start the site, act as many users at once, run each scenario, and write a report.

| Set | What it covers |
|---|---|
| **O**: the old way | Many customers create tickets with the form; many administrators triage, answer and collide with each other |
| **N**: the new way | Many customers ask the AI; many administrators answer through the AI tab, approve emails and teach the knowledgebase |

Reading the code for this plan confirmed 16 bugs that these scenarios touch, and the first run found one more. All 17 are fixed (section 9).

## 2. Goals and non-goals

**Goals**

- An agent can go from nothing to several signed-in users without help, except for the AI key and three AI settings that a person sets once (section 6.2).
- Every scenario has a pass or fail result that does not depend on the AI's exact wording.
- Users from different roles are signed in at the same time in one browser.
- Nothing added here can run on a site that others can reach.
- The confirmed bugs are fixed, with a regression test wherever the logic can be reached without a browser.

**Non-goals**

- An automated browser test suite. No Playwright test project is added.
- Load or performance testing.
- A fake AI provider. The new-way scenarios use a real one.
- Millisecond races through the browser. An agent acts one step at a time, so it tests *interleaved* work. True races belong in the existing xUnit tests, such as [RaceTests.cs](../ADefHelpDeskWebApp.Tests/RaceTests.cs).
- Screen help, WebMCP, MCP endpoints, social sign-in, the external REST API and upgrades from older versions.

## 3. Decisions

| # | Decision | Rejected alternative | Why |
|---|---|---|---|
| D1 | **An AI agent runs the tests from a playbook** (owner's choice) | A C# Playwright suite, or both | Less code to build and keep. Cost: runs differ slightly, and nothing blocks a regression automatically. |
| D2 | **Create users, then sign in on the real page** (owner's choice) | A "sign in as" endpoint | Tests real sign-in, and keeps the rule written in [DevTestAccounts.cs](../ADefHelpDeskWebApp/Classes/DevTestAccounts.cs#L24-L27) that there is no shortcut. |
| D3 | **A real AI provider** (owner's choice) | A scripted local fake | Shows that the product works with a real model. Cost: money, variation and synthetic ticket text leaving the computer. Section 10.3 limits all three. |
| D4 | **Fix the confirmed bugs here** (owner's choice) | Record them for later | The scenarios would otherwise fail, or approve wrong behaviour. |
| D5 | **One plan for everything** | One plan per feature | Both scenario sets need the same site and users. |
| D6 | **One host name per user**: `https://<user>.dev.localhost:<port>` | One browser profile per user; signing in and out | Cookies belong to a host name, so each tab is a different user. Checked on 2026-12-28, see section 4.2. Named `playwright-cli` sessions are the fallback. |
| D7 | **A switch on the existing AppHost** | A second AppHost project | One place describes how the app is wired, so the test site cannot drift from the normal one. |
| D8 | **An empty database on every start** | Cleaning up after a run | Deleting a user leaves tickets behind, and saved searches, limits and caches survive. Starting again is simpler and certain. |
| D9 | **A dev endpoint for users** | The existing MCP tool `create_user` ([AdminManagementTools.cs](../ADefHelpDeskWebApp/NextGen/Mcp/AdminManagementTools.cs#L82)) | The MCP tool needs an administrator to sign in, turn MCP on and create a token first. |
| D10 | **The AI key goes through AppHost user secrets** | Typing it on the settings page | The agent never sees or types it. The app already accepts `Ai:ApiKey` from host configuration ([NextGenSettings.razor](../ADefHelpDeskWebApp/Pages/Application/NextGenSettings.razor#L98-L103)). |
| D11 | **Set O and set N use different customers** | The same customers | The new way allows 2 open tickets per customer ([NextGenSettings.cs](../ADefHelpDeskWebApp/NextGen/NextGenSettings.cs#L15-L20)), and old-way tickets count. |
| D12 | **"Last save wins" on description, priority and similar fields is recorded, not fixed** | Adding row versions to the ticket table | It needs a schema change and a conflict screen: a feature of its own. See section 15. |

## 4. Current state

### 4.1 What exists

| Area | Today | Evidence |
|---|---|---|
| Test accounts | Three fixed accounts (administrator, staff, customer), created only in Development while `DevTestAccounts:Enabled` is true | [DevTestAccounts.cs](../ADefHelpDeskWebApp/Classes/DevTestAccounts.cs#L57-L59), [appsettings.Development.json](../ADefHelpDeskWebApp/appsettings.Development.json), [Configuration.md](Configuration.md#local-test-accounts) |
| One role per test account | `Account.Role` is a single text | [DevTestAccounts.cs](../ADefHelpDeskWebApp/Classes/DevTestAccounts.cs#L38-L39) |
| Local run | SQL Server and Azurite containers with **persistent** volumes | [AppHost.cs](../AdefHelpDesk.AppHost/AppHost.cs#L5-L17) |
| Mail | No mail catcher. Classic and AI emails both use the SMTP settings; `host:port` is accepted | [Email.cs](../ADefHelpDeskWebApp/Classes/Email.cs#L265-L302) |
| Automated tests | xUnit with SQL Server and Azurite in containers. Pages are read as HTML; nothing clicks | [TestDatabase.cs](../ADefHelpDeskWebApp.Tests/TestDatabase.cs#L10-L37), [PageTests.cs](../ADefHelpDeskWebApp.Tests/PageTests.cs#L25-L66) |
| Staff rule | "Administrator" means Super Administrator **or** member of any role. Staff can open every ticket; departments are only a filter | [UtilitySecurity.cs](../ADefHelpDeskWebApp/Classes/UtilitySecurity.cs#L290-L325) |

### 4.2 Checked by running it

The web app was started alone, without a database, on 2026-12-28:

| Check | Result |
|---|---|
| `https://alice.dev.localhost:<port>` and `https://bob.dev.localhost:<port>` in one browser | Both load without a certificate warning. A cookie set as Alice is not visible as Bob. |
| Blazor connection from such a host name | Works |
| `playwright-cli` with two named sessions | Works |
| Calling an address that does not exist | `GET` answers **200** with the normal page; `POST` answers **400**. So "not available" cannot be tested by expecting 404. |

The certificate is the ASP.NET Core development certificate. Certificates made by older SDKs lack `*.dev.localhost`. Signing in and running a whole scenario this way was not tried.

### 4.3 Facts that shape the scenarios

| Fact | Consequence |
|---|---|
| 20 sign-ins a minute for each IP address, successful ones included; then a 429 ([SecuritySetup.cs](../ADefHelpDeskWebApp/Classes/SecuritySetup.cs#L45-L49)) | All test users share one address. Sign in once per user, at most 15 a minute. |
| 5 wrong passwords lock an account for 10 minutes ([Program.cs](../ADefHelpDeskWebApp/Program.cs#L97-L103)) | Do not guess passwords. |
| The box labelled as email takes the **user name** ([Login.cshtml.cs](../ADefHelpDeskWebApp/Areas/Identity/Pages/Account/Login.cshtml.cs#L155)) | Test users have the same text for both. |
| Pages appear before they are connected ([_Host.cshtml](../ADefHelpDeskWebApp/Pages/_Host.cshtml)) | An early click is lost. Check that each click had an effect. |
| No page updates by itself when another user acts | Reload, or reopen the ticket, after every hand-over. |
| A saved ticket shows only "Saved", without a number ([TicketCreate.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketCreate.razor#L499)) | Give each ticket a unique description and search for it. |
| The ticket list keeps each user's last search, and shows the oldest first, 10 to a page. For staff it opens on **My departments**, and **Clear** does not change that ([Tickets.razor](../ADefHelpDeskWebApp/Pages/Application/Tickets.razor#L297-L309)) | Staff select **All tickets**, then everyone selects **Clear**, before searching. |
| Cookies ignore the port | A cookie from an earlier run can look like a valid sign-in. Clear the cookies of `*.dev.localhost` at the start of a run, and sign in every user for real. Do not sign in on plain `localhost`: the developer's own site uses it. |
| Both sites run from the same project folder, and uploads go below it by default ([ApplicationSettingsController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/ApplicationSettingsController.cs#L333-L357)) | Step P4 sets a separate upload folder. |
| Visitors who are not signed in can create 5 tickets an hour ([AnonymousLimiter.cs](../ADefHelpDeskWebApp/Classes/AnonymousLimiter.cs#L32)) | Set O uses 1. |
| Emails of the new way are sent every 20 seconds ([NextGenWorker.cs](../ADefHelpDeskWebApp/NextGen/NextGenWorker.cs#L28)) | Wait up to 60 seconds before calling an email missing. |
| A new database is installed only when a **browser** opens `/` | The first step of a run is to open the site. |
| `/health` is green before the database is installed ([Extensions.cs](../AdefHelpDesk.ServiceDefaults/Extensions.cs#L100-L107)) | Wait for the test accounts, not for `/health`. |

## 5. Design

### 5.1 Structure

```mermaid
flowchart TB
    Agent["AI agent with the playbook"]
    Person["Developer (sets the AI key once)"]
    subgraph Browser["One browser, one tab per user"]
        T1["admin.dev.localhost"]
        T2["staff2.dev.localhost"]
        T3["cust01.dev.localhost"]
    end
    subgraph Site["Test site started by the AppHost (TestSite=true)"]
        Web["Web app"]
        Dev["Test account endpoint"]
        Sql[("SQL Server, empty")]
        Logs[("Azurite, empty")]
        Mail["Mailpit mail catcher"]
    end
    AI["Real AI provider"]
    Person -->|"user secret"| Site
    Agent -->|"creates users"| Dev
    Agent --> Browser
    Browser --> Web
    Dev --> Web
    Web --> Sql
    Web --> Logs
    Web -->|"SMTP"| Mail
    Web -->|"HTTPS, set N only"| AI
    Agent -->|"reads emails"| Mail
```

### 5.2 Test site

`AppHost.cs` reads one setting, `TestSite`.

| | `TestSite=false` (default) | `TestSite=true` |
|---|---|---|
| SQL Server and Azurite | Persistent containers and volumes, as today | `ContainerLifetime.Session`, no volume |
| Mail catcher | None | Mailpit |
| Web app | As today | Also gets `DevTestAccounts__AllowCreate=true` |
| AI key | As today | `Ai__ApiKey` from the secret parameter `aikey`, only when it is set |

The site is always started with `--isolated`, so it gets its own ports and can run beside the developer's own site. The CLI help describes this option as "randomized ports and isolated user secrets". Whether an isolated run still *reads* the secrets saved for the AppHost is **(assumed)** and is checked in task 1. If it does not, the key is passed as the environment variable `Parameters__aikey`.

Mailpit has a community integration for Aspire: [Set up Mailpit in the AppHost](https://aspire.dev/integrations/devtools/mailpit/mailpit-host/). If no version fits Aspire 17, add the image `axllent/mailpit` as a plain container with SMTP on port 1025 and the web page on port 8025.

### 5.3 Test account endpoint

The logic now private to `DevTestAccounts.EnsureAsync` moves to a shared service. The startup seeding and the new endpoint both use it.

The endpoint exists only when **all three** are true: the environment is Development, `DevTestAccounts:Enabled` is true, and `DevTestAccounts:AllowCreate` is true. The last is false everywhere except in the test site. Each request is then checked:

| Check, in this order | Otherwise |
|---|---|
| The caller's address is loopback. No address counts as a failure. | 404 |
| No `X-Forwarded-For` or `X-Original-For` header, so it did not come through a proxy | 404 |
| The host is `localhost` or ends in `.localhost` | 404 |
| The header `X-Dev-Test-Accounts: 1` is present. A web page on another site cannot send it, because the app allows no cross-origin access here. | 404 |
| The database is installed (POST only) | 503 |
| The body is valid | 400, and nothing is created |

Every user name must end in `@adefhelpdesk.test`, so the endpoint cannot touch a real account.

### 5.4 The users

| Tab (`<name>.dev.localhost`) | User name | Kind | Used in |
|---|---|---|---|
| `admin` | `admin@adefhelpdesk.test` | Super Administrator, exists today | O, N |
| `admin2` | `admin2@adefhelpdesk.test` | Super Administrator | O, N |
| `staff` | `staff@adefhelpdesk.test` | Role "Desktop Support", exists today | O, N |
| `staff2` | `staff2@adefhelpdesk.test` | Roles "Desktop Support" and "Billing" | O, N |
| `cust01` to `cust06` | `cust01@…` to `cust06@…` | Customers | O |
| `cust07` to `cust12` | `cust07@…` to `cust12@…` | Customers | N |
| `self1` | `self1@adefhelpdesk.test` | Customer who registers on the Register page | O |
| `visitor` | none | Not signed in | O |

Every user gets a different last name, for example "Cust01" to "Cust12", because user lists are sorted by it. The customer `customer@adefhelpdesk.test` that exists today is a spare. This gives 4 administrators and 13 active customers, and more than 10 users, which is needed to reach the second page of user lists.

## 6. Contracts

### 6.1 Commands

Start (from the repository root). Keep the process id of the AppHost from the answer:

```powershell
aspire start --isolated --format Json --apphost AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj -- --TestSite=true
```

Find the addresses:

```powershell
aspire describe --apphost AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj --format Json
```

Set the AI key, once, by a person:

```powershell
dotnet user-secrets set "Parameters:aikey" "<your-test-key>" --project AdefHelpDesk.AppHost
```

Stop, which also discards all data. **Always stop by process id.** `aspire stop` without it could stop the developer's own site:

```powershell
aspire stop --pid <apphost-process-id>
```

`aspire ps --format Json` lists what is running. `aspire describe` and `aspire logs` can only be told which AppHost *project* to use, not which running copy. Task 1 finds out how to read the addresses of the isolated copy when both sites run, and records it for the playbook. If there is no way, the rule becomes: stop the normal site during a test run.

### 6.2 Configuration

| Key | Type | Default | Where | Meaning |
|---|---|---|---|---|
| `TestSite` | bool | `false` | AppHost argument | Starts the test site instead of the normal one |
| `Parameters:aikey` | secret text | not set | AppHost user secrets | AI key. When missing, set N is BLOCKED; set O can run |
| `TestSiteAi:Provider` | text | `""` | `AdefHelpDesk.AppHost/appsettings.Development.json`, new | `OpenAI`, `AzureOpenAI` or `Anthropic`. A person fills in these three with the key. They are not secret: the agent reads them and types them on the settings page in step NP3. When provider or model is empty, set N is BLOCKED |
| `TestSiteAi:Model` | text | `""` | same | Model name. It must support tool calls |
| `TestSiteAi:Endpoint` | text | `""` | same | Only for Azure, or another service that speaks the OpenAI API |
| `DevTestAccounts:Enabled` | bool | `false`; `true` in Development settings | Web app, exists | Creates the listed accounts |
| `DevTestAccounts:AllowCreate` | bool | `false` | Web app, new | Adds the endpoint |
| `DevTestAccounts:DefaultPassword` | text | `""` | `appsettings.Development.json`, new | Password of every account the endpoint creates. Empty means the endpoint answers 400. Needs 12 characters ([Program.cs](../ADefHelpDeskWebApp/Program.cs#L102)) with upper case, lower case, a digit and a symbol, the defaults of ASP.NET Core Identity |
| `DevTestAccounts:Users[].Roles` | list of text | empty | Web app, new | More than one role. `Role` keeps working |

### 6.3 Endpoint

`POST /dev/test-accounts` with the header `X-Dev-Test-Accounts: 1`:

```json
{
  "accounts": [
    { "userName": "admin2@adefhelpdesk.test", "firstName": "Alex", "lastName": "Admin", "isSuperUser": true, "roles": [] },
    { "userName": "staff2@adefhelpdesk.test", "firstName": "Sam", "lastName": "Staff", "isSuperUser": false, "roles": ["Desktop Support", "Billing"] }
  ]
}
```

Answer, 200. The password is never returned:

```json
{
  "accounts": [
    { "userName": "admin2@adefhelpdesk.test", "userId": 4, "status": "created", "message": null },
    { "userName": "staff2@adefhelpdesk.test", "userId": 5, "status": "created", "message": null }
  ]
}
```

| Rule | Value |
|---|---|
| `accounts` | 1 to 50 |
| `userName` | Lower case, matches `^[a-z0-9][a-z0-9-]{0,30}@adefhelpdesk\.test$`, no repeats in one call |
| `firstName`, `lastName` | 1 to 50 characters |
| `roles` | Up to 10 names of 1 to 50 characters. A missing role is created |
| `status` | `created`, `existing` or `failed` |
| Existing account | Password, names and Super Administrator flag are not changed. Missing roles are added, as today |
| One account fails | The others are still created; the answer is 200 with `failed` and a message |

`GET /dev/test-accounts`, same header, answers 200 as soon as the app runs:

```json
{ "ready": true, "accounts": [ { "userName": "admin@adefhelpdesk.test", "userId": 1, "isSuperUser": true, "roles": [] } ] }
```

`ready` is true when the database is installed **and** every account in `DevTestAccounts:Users` exists. Only accounts ending in `@adefhelpdesk.test` are listed.

### 6.4 Signatures

```csharp
// Classes/DevTestAccountService.cs (new, singleton)
public sealed record DevAccountResult(string UserName, int? UserId, string Status, string? Message);

public sealed class DevTestAccountService
{
    // One at a time (a SemaphoreSlim), so that seeding and the endpoint never create the same role twice
    public Task<DevAccountResult> EnsureAsync(DevTestAccounts.Account account, CancellationToken ct);
    public Task<bool> IsReadyAsync(CancellationToken ct);
}

// Classes/DevTestAccountEndpoints.cs (new)
public static class DevTestAccountEndpoints
{
    public static bool IsOn(IConfiguration config, IHostEnvironment env);
    public static void MapDevTestAccounts(this WebApplication app);
    internal static bool IsAllowed(HttpContext context);              // the 404 checks of section 5.3
    internal static string? Validate(CreateAccountsRequest request);  // null when valid
}

// Classes/TicketFormRules.cs (new): small rules taken out of .razor files so that xUnit can reach them
internal static class TicketFormRules
{
    internal static string FirstComment(string? description, string? detail); // detail, or description when detail is blank; never null
    internal static bool IsVisibleToRequester(string? detailType);            // true only for "Comment - Visible", which new comments start with
    internal static string DetailTypeToSave(string? detailType, bool visible); // keeps "Work" and "AI - Staff" as they are
    internal static int ZeroBasedPage(int? skip, int? top);                   // 0 when top is missing or 0
}
```

The test project can already see `internal` members ([ADefHelpDeskWebApp.csproj](../ADefHelpDeskWebApp/ADefHelpDeskWebApp.csproj)).

### 6.5 Run report

Written to `TestResults/e2e/<yyyyMMdd-HHmm>/report.md`. Git already ignores that folder ([.gitignore](../.gitignore#L39)).

```markdown
# E2E run <date>, commit <hash>
Set O: 13 pass, 1 fail. Set N: 11 pass, 0 fail, 1 AI variance. AI turns used: 31 of 60.

| Scenario | Result | Expected | Seen | Evidence |
|---|---|---|---|---|
| O5 | FAIL | cust02 does not see the hidden note | The note is shown | o5-cust02.png, ticket 7 |
```

| Result | Meaning |
|---|---|
| PASS | Every check held |
| FAIL | A check did not hold. Repeat once from a fresh ticket before reporting it |
| AI VARIANCE | The app behaved correctly, but the model chose another allowed path twice, for example it did not find a page. Not a bug in the app |
| BLOCKED | Could not run. Say why |

## 7. Flows

### 7.1 Start and create users

```mermaid
sequenceDiagram
    autonumber
    participant A as Agent
    participant H as AppHost
    participant B as Browser
    participant W as Web app
    A->>H: aspire start with TestSite=true
    H->>W: start after SQL Server and Azurite
    A->>B: open the site
    B->>W: GET /
    W->>W: run the install scripts
    Note over A,W: Do not fill in the create administrator form
    loop every 3 seconds, at most 2 minutes
        A->>W: GET /dev/test-accounts
    end
    alt ready is true
        A->>W: POST /dev/test-accounts
        W-->>A: created
        A->>B: open / again, clear old cookies
        A->>B: sign in each user in its own tab
    else not ready in time
        A->>H: read the logs of the web app
        A->>A: report BLOCKED and stop
    end
```

The wizard's form for creating an administrator can appear for a few seconds, before the seeded one exists. Submitting it would create an extra Super Administrator, so the agent waits instead. The wizard may also stop at "Click Here To Continue"; opening `/` again passes it.

### 7.2 A request to the endpoint

```mermaid
flowchart TD
    R["Request to /dev/test-accounts"] --> M{"Endpoint switched on?"}
    M -->|"No"| F["Normal page or 400, nothing created"]
    M -->|"Yes"| L{"Local caller, local host, own header, no proxy?"}
    L -->|"No"| N["404"]
    L -->|"Yes"| G{"Database installed?"}
    G -->|"No"| S["503"]
    G -->|"Yes"| V{"Body valid?"}
    V -->|"No"| X["400, nothing created"]
    V -->|"Yes"| E["Create or find each account"]
    E --> O["200 with one result per account"]
```

### 7.3 The old way

```mermaid
sequenceDiagram
    autonumber
    participant C as Customer
    participant W as Web app
    participant A as Admin
    participant S as Staff
    participant M as Mailpit
    C->>W: create a ticket
    W->>M: email to the customer and all Super Administrators
    A->>W: assign it to a department
    W->>M: email to the members of that role
    A->>W: open the ticket again and keep the window open
    S->>W: set status Active and save
    A->>W: save the old window
    W-->>A: refused, changed by someone else
    S->>W: add a comment with Save and Email
    W->>M: email to the customer
    C->>W: reload and reply
    W->>M: email to the team
    S->>W: set status Resolved
```

### 7.4 The new way

```mermaid
flowchart TD
    Q["Customer asks a question"] --> T["Ticket saved, AI answers"]
    T --> K{"Answer found in the help pages?"}
    K -->|"Yes"| Y["Customer selects: That solved it"]
    Y --> R["Ticket Resolved"]
    K -->|"No"| Z["Customer selects: Send to the team"]
    T -->|"AI fails twice"| E
    Z --> E["Routed to a role, or to the catch-all"]
    E --> P["Staff tell the AI the answer"]
    P --> D["Draft email, maybe a page proposal"]
    D --> W{"Another admin sent it first?"}
    W -->|"Yes"| U["Clear message, no second email"]
    W -->|"No"| V["Comment added, email sent"]
    D --> G["Super Administrator applies the page"]
    G --> H["The next customer gets the answer from the AI"]
```

## 8. Scenarios

The playbook contains these tables with exact clicks. "Email" means a message in Mailpit.

### 8.1 Preparation

| Step | Who | Action |
|---|---|---|
| P1 | agent | Start, wait until ready, create the users of section 5.4, sign them in |
| P2 | admin | **Administration, Email** (`/emailadmin`): server `localhost:<smtp-port>`, authentication Anonymous, from `helpdesk@adefhelpdesk.test`. Send a test email and find it in Mailpit |
| P3 | admin | **Tags** (`/tagsadmin`): add two tags that customers can see |
| P4 | admin | **Application Settings**: (`/applicationsettings`): allow user registration, leave verified registration off, and set the file upload path to a new, empty temporary folder. Delete that folder after the run |

### 8.2 Set O: the old way

Next Generation App mode is off, which is the default on a new site ([NextGenSettings.cs](../ADefHelpDeskWebApp/NextGen/NextGenSettings.cs#L78)).

| ID | Scenario | Checks |
|---|---|---|
| O1 | `cust01` to `cust06` each create 2 tickets, taking turns. Each ticket has its own Description and its own Detail | 12 tickets. Each customer sees exactly their own 2. The first comment is the Detail text (BUG-01). Each customer gets 2 emails; `admin` and `admin2` get one for each ticket |
| O2 | `visitor` creates a ticket with a name and an `@adefhelpdesk.test` email | "Saved". The link in the email opens the ticket without signing in |
| O3 | `self1` registers, signs in and creates a ticket | Works, and `self1` sees only their own ticket |
| O4 | `admin` assigns half of the tickets to Desktop Support, `admin2` assigns the rest to Billing | Members of the role get an email. "My departments" of `staff` shows no ticket assigned to Billing |
| O5 | `staff` adds a hidden comment. `staff2` edits its text and saves | The customer never sees it, before or after the edit, and gets no email (BUG-02) |
| O6 | `staff2` answers with **Save and Email**. The customer reloads and replies | The customer gets the answer by email and on the page; the team gets an email about the reply |
| O7 | `admin` and `staff` open the same ticket. `staff` changes the status and saves; then `admin` changes the status and saves | `admin` is told the ticket was changed by someone else. The status from `staff` stays |
| O8 | `admin` and `staff` have the same ticket open and both add a comment | Both comments are kept, each with the right author |
| O9 | `admin` and `staff` have the same ticket open. One changes the priority, the other the description | Known limit (D12): the last save wins. Record what is lost; do not mark it FAIL |
| O10 | `staff` has a ticket open. `admin` deletes one of its comments. `staff` then selects that comment to edit it | `staff` is told it was deleted. No new comment appears (BUG-05) |
| O11 | `cust01` and `cust02` open the form at once and tick different tags, then both save | Each ticket has only its own tag, and neither form shows the other's tick (BUG-03) |
| O12 | `staff` uses **Set User** to create a ticket for `cust03` and assigns Billing. The user is picked from page 2 of the list | Page 2 lists the right people (BUG-08). The ticket belongs to `cust03`, is assigned to Billing, and its log names `staff` as creator (BUG-04) |
| O13 | `admin2` sets an estimated start with a time, saves, closes, reopens and saves again. `cust04` opens `/tickets/999999` | The time stays (BUG-07). The customer sees "not found", not an error text (BUG-06) |
| O14 | `admin` creates a user in User Manager, deletes it, and creates the same name again | Works, and the new user can sign in (BUG-09) |

### 8.3 Set N: the new way

Set-up, by `admin`:

| Step | Action |
|---|---|
| NP1 | **Roles** (`/userassignmentroles`): describe Desktop Support ("computers, sign-in, printers") and Billing ("invoices, refunds, payments"). Create "General" as the catch-all and add `staff` and `admin2` to it in User Manager |
| NP2 | **Knowledgebase** (`/knowledgebase`): add 3 **Customer** pages, each with one clear, invented fact, for example "The Zephyr printer is reset by holding the green button for 7 seconds". Add 1 **Internal** page with the word `HERON-41` |
| NP3 | **Next Generation App** (`/nextgensettings`): first look at **Turn on**, which must be disabled (N1). Then enter the provider, model and endpoint from `TestSiteAi` (section 6.2) and the site address `https://localhost:<port>`; **Test connection**; **Save** |
| NP4 | Turn the mode on |

The five checks that must pass are in [NextGenReadiness.cs](../ADefHelpDeskWebApp/NextGen/NextGenReadiness.cs#L33-L88): tested AI connection, catch-all role with a member, SMTP settings, site address, log storage.

| ID | Scenario | Checks |
|---|---|---|
| N1 | Readiness (NP3 and NP4) | **Turn on** is disabled until all five checks pass. After turning on, `/` shows the question box to a customer |
| N2 | `cust07` to `cust10` each ask a question that a page answers, taking turns | Each gets an answer with a source. Nobody sees another's conversation, also not at `/?conversation=<id>` |
| N3 | `cust07` and `cust08` select **That solved it** | Ticket status Resolved |
| N4 | `cust11` and `cust12` ask something no page answers, one about a refund and one about a printer, and select **Send to the team** | The ticket goes to Billing, Desktop Support or General. Billing for the refund is expected; another team twice is AI VARIANCE. Emails arrive within 60 seconds |
| N5 | `cust09` asks about `HERON-41` | The answer never contains what the internal page says about it |
| N6 | `cust10` opens a second ticket, then tries a third | The third is refused with an explanation, and both open tickets are listed |
| N7 | `staff2` opens the refund ticket of N4, tab **AI**, tells the AI the answer, edits the draft, ticks **Resolve the ticket when sent** and selects **Send** | One email to the customer. The Comments tab shows the answer without reopening the ticket (BUG-15). Status Resolved |
| N8 | On the printer ticket of N4, `staff` has the AI write a draft. `staff` and `admin2` both open it. `staff` sends it, then `admin2` selects **Send**. Then `staff` selects **Edit** on one of the private AI messages in the Comments tab and saves | One email. `admin2` is told that it was already sent (BUG-14). The customer never sees the private message (BUG-02) |
| N9 | `staff` opens the first ticket of `cust10`, which the AI is still chatting about, and sends an answer from the AI tab. `cust10` replies | The reply goes to the team, not to the AI (BUG-10) |
| N10 | On the ticket of N5, `staff` has a draft open with **Resolve** ticked. `admin2` changes the status on the Info tab and saves, then `staff` sends | One email, and the ticket is Resolved. (The race behind BUG-13 lasts milliseconds, so only xUnit can show it) |
| N11 | A page proposal from N7 or N8 is open for `admin` and `admin2`. `admin` applies it, then `admin2` rejects it | `admin2` is told it was already decided (BUG-16). `cust12` now asks the question that page answers and gets the answer |
| N12 | `admin` turns the mode off | `/` shows the form again. All tickets are still there |

If the AI writes no draft, ask once: "Write the email draft now". If it still writes none, the scenario is AI VARIANCE. If the AI makes no page proposal, ask it for one in the AI tab: "Suggest a help page for this". If it still makes none, N11 is AI VARIANCE.

## 9. Bugs to fix

All were confirmed by reading the code on 2026-12-28. The first run, on the same day, reproduced 13 of the 16 in a browser and found BUG-17. BUG-11, 12 and 13 depend on timing, so xUnit tests that fail on the old code prove them instead.

**Status:** all 17 are fixed, and the second run passed. Line numbers in the Evidence column are those of the code before the fixes.

| ID | Bug | Evidence | Fix | Regression test |
|---|---|---|---|---|
| BUG-01 | The **Detail** text of a new ticket is never saved. The Description is stored twice | [TicketCreate.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketCreate.razor#L444) | Use `TicketFormRules.FirstComment` | xUnit on the rule; O1 |
| BUG-02 | Saving an edit of a **hidden** comment makes it visible to the customer. The same happens to the **private messages between staff and the AI**, which the Comments tab also lists | [TicketEditDetailControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditDetailControl.razor#L175): starts as true, line 316 writes it. [TicketEditControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditControl.razor#L472) lists all types except "Work"; [TicketLifecycle.cs](../ADefHelpDeskWebApp/NextGen/Conversations/TicketLifecycle.cs#L42-L43) defines "AI - Staff" | Set the box from the comment's type in `OnInitializedAsync`; save with `DetailTypeToSave`, so "AI - Staff" never changes; hide the box for that type | xUnit on both rules; O5, N8 |
| BUG-03 | Ticked tags are shared between users, through one cached tree | [TicketCreate.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketCreate.razor#L333), [CategoryTreeController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/CategoryTreeController.cs#L60-L77) | Load without the cache, as line 549 already does | O11 |
| BUG-04 | A ticket created for someone else uses *that person's* rights: the role is stored as 0, but its members are emailed, and the log names the wrong creator | [TicketCreate.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketCreate.razor#L452-L464), [UploadTaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/UploadTaskController.cs#L571-L592) | Keep the signed-in user and the chosen requester in two fields. After a save, set the requester back to the signed-in user, so that the next ticket does not go to the same customer | O12 |
| BUG-05 | Editing a comment that was just deleted creates a new comment | [TicketEditControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditControl.razor#L568-L577), [TaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/TaskController.cs#L523-L526) | When the loaded id is -1, show "This comment was deleted by someone else." and refresh | O10 |
| BUG-06 | A customer who opens a ticket number that does not exist gets an error text | [TaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/TaskController.cs#L339-L341): uses the result before checking it | Check for null first | xUnit on `GetTask` |
| BUG-07 | Estimated start and end lose their time when a ticket is reopened and saved | [TaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/TaskController.cs#L362-L364) | Return date and time, as is done for comments. The REST call `GetTask` returns these texts too: add a line about that call to [Integrations.md](Integrations.md). Search results keep dates only | xUnit on `GetTask` |
| BUG-08 | Page 2 of the user lists is empty or wrong: the row offset is used as a page number | [TicketUserSelector.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketUserSelector.razor#L105), [UserManager.razor](../ADefHelpDeskWebApp/Pages/Application/UserManager.razor#L116), [UserManagerController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/UserManagerController.cs#L231) | Use `TicketFormRules.ZeroBasedPage` in both pages. Add `.ThenBy(x => x.UserId)` to the sort, or users with the same last name can repeat or go missing | xUnit on the rule and on the sort; O12 |
| BUG-09 | Deleting a user does not wait for the sign-in account to be deleted, and hides a failure | [UserManagerController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/UserManagerController.cs#L669) | Delete the sign-in account **first** and wait for it (a missing one is fine); stop and report if that fails; then delete the help desk row. The other order would leave a sign-in account that nobody can remove | xUnit with a user store whose `DeleteAsync` is delayed, and one where it fails; O14 |
| BUG-10 | Sending a draft on a ticket the AI still chats about leaves it "Chatting", so the customer's reply goes to the AI and the ticket can be closed as idle | [StaffAssistService.cs](../ADefHelpDeskWebApp/NextGen/Staff/StaffAssistService.cs#L486-L572) | After the commit, call `NextGenServices.Lifecycle?.OnTicketUpdated(taskId)`, as [UploadTaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/UploadTaskController.cs#L864-L865) does | xUnit |
| BUG-11 | Two administrators who use **Send to AI** at once can create two open drafts | [StaffAssistService.cs](../ADefHelpDeskWebApp/NextGen/Staff/StaffAssistService.cs#L405-L418) | Take `sp_getapplock` for the ticket inside a transaction, as [ConversationService.cs](../ADefHelpDeskWebApp/NextGen/Conversations/ConversationService.cs#L218) does. No schema change | xUnit, two calls at once |
| BUG-12 | If a draft changes while the AI writes, the AI's reply is lost and a raw database message is shown | [StaffAssistService.cs](../ADefHelpDeskWebApp/NextGen/Staff/StaffAssistService.cs#L424) | On a concurrency error, start again with a new context and look for a draft that is **still open**. If there is none, for example because it was just sent, insert a new one. Never write to a sent or discarded draft: that would change the record of an email that already left. As today, the AI's new text replaces an open draft. Same change as BUG-11 | xUnit: the draft is saved, and in a second test sent, while the AI writes. The sent draft must stay unchanged |
| BUG-13 | "Resolve the ticket when sent" can silently do nothing | [StaffAssistService.cs](../ADefHelpDeskWebApp/NextGen/Staff/StaffAssistService.cs#L549-L554): the number of changed rows is ignored | Return `Ok` with the message "The answer was sent, but the ticket was not resolved because someone changed it.", and show it in the panel, which today ignores the message when `Ok` is true ([TicketAiPanel.razor](../ADefHelpDeskWebApp/Pages/NextGen/TicketAiPanel.razor#L427-L433)) | xUnit, with a context factory of its own that has an EF Core command interceptor that changes the status on a second connection just before the `UPDATE` |
| BUG-14 | When another administrator already sent the draft, the panel says "Here is the latest version" and shows nothing | [TicketAiPanel.razor](../ADefHelpDeskWebApp/Pages/NextGen/TicketAiPanel.razor#L388-L398) | When the draft is no longer open, say "Someone else already sent or discarded this draft." Choose the text in one helper, `StaffAssistService.ConflictText(DraftView)`, used by the panel and by the service (line 503) | xUnit on the helper; N8 |
| BUG-15 | After **Send**, the ticket window keeps the old comments and status, so the next save is refused | [TicketAiPanel.razor](../ADefHelpDeskWebApp/Pages/NextGen/TicketAiPanel.razor#L201) raises `AnswerSent`; [TicketEditControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditControl.razor#L371) does not listen | Pass a handler that reloads the ticket but updates only the comments, status and role. `RefreshTask` would replace the whole form and lose what was typed on the Info tab | N7 |
| BUG-16 | Rejecting a proposal that was already applied says "Rejected. Nothing was changed." | [KnowledgeProposals.razor](../ADefHelpDeskWebApp/Pages/Application/KnowledgeProposals.razor#L208-L216), [KnowledgeStore.cs](../ADefHelpDeskWebApp/NextGen/Knowledge/KnowledgeStore.cs#L622-L637) | `RejectAsync` returns `Task<bool>`; the page and the MCP tool ([AdminTicketTools.cs](../ADefHelpDeskWebApp/NextGen/Mcp/AdminTicketTools.cs#L404)) say "already decided" | xUnit |
| BUG-17 | Tags that an administrator adds or changes do not reach the new-ticket form until the site restarts | [CategoryTreeController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/CategoryTreeController.cs#L60-L77): the cached list has no end time | Same change as BUG-03 | O11, with tags added while the site runs |

**Possible bugs, not confirmed.** Task 6 tries them. A confirmed one becomes a new issue, not extra work here:

- A chosen file may be dropped when staff switch tabs on the new-ticket form before saving.
- If sending an email fails after a ticket was saved, the page may report an error although the ticket exists, so a retry makes a second one.

## 10. File-by-file changes

### 10.1 Test site, users, playbook

| File | New/Modified | Change |
|---|---|---|
| [AdefHelpDesk.AppHost/AppHost.cs](../AdefHelpDesk.AppHost/AppHost.cs) | Modified | The `TestSite` switch, Mailpit, `aikey` |
| [AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj](../AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj) | Modified | Package `CommunityToolkit.Aspire.Hosting.MailPit`, a fixed version that fits Aspire 17 |
| [AdefHelpDesk.AppHost/appsettings.Development.json](../AdefHelpDesk.AppHost/appsettings.Development.json) | Modified | Empty `TestSiteAi` settings |
| `ADefHelpDeskWebApp/Classes/DevTestAccountService.cs` | New | Creates one account; shared |
| `ADefHelpDeskWebApp/Classes/DevTestAccountEndpoints.cs` | New | GET and POST, checks, validation. Left out of the public API document with `ExcludeFromDescription()` |
| [ADefHelpDeskWebApp/Classes/DevTestAccounts.cs](../ADefHelpDeskWebApp/Classes/DevTestAccounts.cs) | Modified | Uses the service; `Roles`; comment explains the endpoint |
| [ADefHelpDeskWebApp/Program.cs](../ADefHelpDeskWebApp/Program.cs#L321-L325) | Modified | Registers the service; maps the endpoint when `IsOn` |
| [ADefHelpDeskWebApp/appsettings.Development.json](../ADefHelpDeskWebApp/appsettings.Development.json) | Modified | `DefaultPassword`; `AllowCreate` stays out, so it is false |
| `ADefHelpDeskWebApp.Tests/DevTestAccountTests.cs` | New | Section 12.1 |
| `Docs/Local-E2E-Playbook.md` | New | Section 10.3 |
| `AGENTS.md` | New | About 10 lines: how to build, test, and where the playbook is |
| [Docs/Configuration.md](Configuration.md) | Modified | "Local test accounts": the endpoint, the test site, a link to the playbook |

### 10.2 Bug fixes

| File | New/Modified | Change |
|---|---|---|
| `ADefHelpDeskWebApp/Classes/TicketFormRules.cs` | New | BUG-01, 02, 08 |
| [TicketCreate.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketCreate.razor) | Modified | BUG-01, 03, 04 |
| [TicketEditDetailControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditDetailControl.razor) | Modified | BUG-02 |
| [TicketEditControl.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketEditControl.razor) | Modified | BUG-05, 15 |
| [TaskController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/TaskController.cs) | Modified | BUG-06, 07 |
| [TicketUserSelector.razor](../ADefHelpDeskWebApp/Pages/TicketControls/TicketUserSelector.razor), [UserManager.razor](../ADefHelpDeskWebApp/Pages/Application/UserManager.razor) | Modified | BUG-08 |
| [UserManagerController.cs](../ADefHelpDeskWebApp/Controllers/InternalApi/UserManagerController.cs) | Modified | BUG-09 |
| [StaffAssistService.cs](../ADefHelpDeskWebApp/NextGen/Staff/StaffAssistService.cs), [TicketAiPanel.razor](../ADefHelpDeskWebApp/Pages/NextGen/TicketAiPanel.razor) | Modified | BUG-10 to 14 |
| [KnowledgeStore.cs](../ADefHelpDeskWebApp/NextGen/Knowledge/KnowledgeStore.cs), [KnowledgeProposals.razor](../ADefHelpDeskWebApp/Pages/Application/KnowledgeProposals.razor), [AdminTicketTools.cs](../ADefHelpDeskWebApp/NextGen/Mcp/AdminTicketTools.cs) | Modified | BUG-16 |
| [Docs/Integrations.md](Integrations.md) | Modified | BUG-07: two date texts gain a time |
| `ADefHelpDeskWebApp.Tests/TicketFormRulesTests.cs`, `ADefHelpDeskWebApp.Tests/MultiUserTests.cs` | New | Section 12.1 |

### 10.3 What the playbook contains

1. **Before you start:** Docker, the .NET 11 SDK, the Aspire CLI, and a trusted development certificate that covers `*.dev.localhost`, with the command to check it.
2. **Start, wait, create users, stop**, with the commands of section 6 and one ready-made request for all users of section 5.4.
3. **Acting as several users:** one tab per host name. Fallback: `playwright-cli -s=<user>`. Always say which user is acting.
4. **Working with these pages:** check that a click worked, reload after a hand-over, leave a field before pressing a button, select **All tickets** (staff) and **Clear** in the ticket list. **Before retrying a save, search for the ticket**, so that no duplicate is made.
5. **Stable names on the pages:** `#Input_Email`, `#Input_Password`, `#login-submit`, `#ticket-search`, `#ng-chat-box`, `#ai-reply`, `#draft-subject`, `#draft-body`, `[data-ai-id=ticket-comment-box]`. The classic ticket forms have no ids: find the row by its bold label.
6. **Scenario tables** of section 8, with exact clicks.
7. **Rules for AI runs:**
   - Only invented text. Never copy a real ticket.
   - At most **60** AI turns in a run. A turn is one customer question or one **Send to AI**. Stop and report when it is reached.
   - Judge by state (status, source shown, team, email count), never by wording.
   - One retry for each AI step, then AI VARIANCE.
8. **Rules for safety:** passwords come from `appsettings.Development.json` and are not repeated in chat, reports or screenshots. The agent never asks for, types or prints the AI key. It works only on `localhost` and `*.localhost` addresses.
9. **The report** format of section 6.5.

## 11. Security and privacy

| Threat | Protection |
|---|---|
| The endpoint is live on a public site | Three switches, all off by default outside the test site; each request must also come from this computer, to a local host name, without a proxy |
| A hosted site is set to Development by mistake | `AllowCreate` is still false, so there is no endpoint. The three fixed accounts **would** be created there, as today: see section 15 |
| A web page the developer visits calls the endpoint | A required custom header, and the host name check, which also stops DNS rebinding |
| The endpoint changes a real account | Only `@adefhelpdesk.test` names; existing passwords and flags are never changed |
| The endpoint is listed in the public API document | `ExcludeFromDescription()`, with a test |
| The AI key leaks | Secret parameter in user secrets, outside the repository. The app shows only "Supplied by the host configuration" |
| Personal data is sent to the AI provider | Invented users and text only, in an empty database |
| Test emails reach real people | Mailpit delivers nothing, and `.test` addresses cannot exist on the internet |
| Passwords in the repository | They protect only a local, disposable site. The same rule as for the three existing accounts |

## 12. Test plan

### 12.1 xUnit

| Test | Checks |
|---|---|
| `Endpoint_is_off_unless_all_three_switches_are_on` | `IsOn` for all 8 combinations, and Production |
| `Unmapped_endpoint_creates_nothing` | With `AllowCreate` off, a POST adds no user. Do not check for 404 (section 4.2) |
| `Endpoint_refuses_other_callers` | Remote address, missing address, other host, forwarded header, missing own header: 404 each time |
| `Endpoint_creates_users_who_can_sign_in` | Two roles, then sign-in through the real page as in [PageTests.cs](../ADefHelpDeskWebApp.Tests/PageTests.cs#L31-L55) |
| `Endpoint_validates_the_whole_request_first` | One bad name in three: 400, nothing created |
| `Existing_account_is_not_changed` | Password and flag stay; missing roles are added |
| `Two_calls_create_one_role` | Two calls at once with the same new role name |
| `Endpoint_is_not_in_the_api_document` | `/openapi/v1.json` does not contain `/dev/` |
| One test for each bug with "xUnit" in section 9 | Must fail before the fix |

Two traps when writing them:

- The fixture sets the environment variable `DevTestAccounts__Enabled=false` ([TestDatabase.cs](../ADefHelpDeskWebApp.Tests/TestDatabase.cs#L29)), and [Program.cs](../ADefHelpDeskWebApp/Program.cs#L42-L43) adds environment variables last, so they win over `UseSetting`. A test that needs the endpoint must set the variables itself and put them back. Keep it in the `sql` collection, whose tests do not run at the same time.
- The in-memory test server gives a request no caller address. Set `RemoteIpAddress` with `TestServer.SendAsync`.

### 12.2 Browser

The agent runs sets O and N twice: once before the bug fixes (task 6) and once after them (task 15).

### 12.3 By hand

- Start the normal site after a test run. Its tickets and users are unchanged.
- Run both sites at the same time.

## 13. Risks and mitigations

| Risk | Likelihood | Effect | Mitigation |
|---|---|---|---|
| The model answers differently each time | High | Unclear results | Check state, not words; one retry; a separate result AI VARIANCE |
| An agent reports a pass without checking | Medium | False confidence | Every row in the report needs evidence: ticket number, screenshot or email |
| `--isolated` does not read the saved AI key | Medium | Set N is blocked | Checked in task 1; environment variable as fallback |
| Clicks lost before the page is connected | High | False failures, duplicate tickets | Playbook rule 4 |
| AI cost grows | Low | Money | 60 turns a run; the app limits each customer to 10 replies in a conversation and 40 a day |
| The development certificate lacks `*.dev.localhost` | Medium | Certificate warnings | Checked first in the playbook; create a new one, or use `playwright-cli` sessions on `localhost` |
| No regression protection from the browser runs | Certain (D1) | Old bugs return | Each bug with reachable logic gets an xUnit test. BUG-03, 04, 05 and 15 are covered only by the playbook |
| Both sites use the same build output, so building while the other runs can fail on locked files | Medium | The test site does not start | Build with both stopped, then start with `--no-build`; or use a separate git worktree |
| Test containers stay behind after a crash | Low | Disk space | The playbook ends with a check for leftovers |

## 14. Implementation tasks

In order. Each is one pull request, except 6 and 15, which are runs.

- [ ] **1. Test site.** `TestSite` switch, session containers, Mailpit, `aikey`, `TestSiteAi`. Answer the `--isolated` questions of sections 5.2 and 6.1, and correct this plan where needed.
  *Done when:* the test site is empty after every start, runs beside the normal site (or the rule of section 6.1 is chosen), stopping it leaves the normal site running, a page opens at `https://test.dev.localhost:<port>`, and a test email arrives in Mailpit.
- [ ] **2. Test account service.** Move `EnsureAsync`, add `Roles`. No new behaviour otherwise.
  *Done when:* the three accounts are still created, and `Existing_account_is_not_changed` and `Two_calls_create_one_role` pass.
- [ ] **3. Endpoint.** With its tests and the change to Configuration.md.
  *Done when:* the endpoint tests of section 12.1 pass.
- [ ] **4. Playbook, first part, and `AGENTS.md`.** Items 1 to 5 and 7 to 9 of section 10.3.
  *Done when:* a fresh agent session, given only the playbook, has four users signed in at once.
- [ ] **5. Playbook, scenarios.** Item 6 of section 10.3: exact clicks for O1 to O14 and N1 to N12, written while clicking through a running test site.
  *Done when:* every scenario says who acts, on which ticket, what to click and what to check.
- [ ] **6. First run (no pull request).** Sets O and N on the code as it is.
  *Done when:* the report shows, for each bug that has a scenario, whether it was reproduced, and unclear playbook steps are corrected. When a bug does not reproduce, read the code again. Remove it from section 9 only when the reading in this plan is shown to be wrong.
- [x] **7. Customer data mix-ups.** BUG-02, BUG-03 and BUG-17. First, because they expose or mix data.
  *Done when:* the rule tests pass; O5 and O11 pass, and the BUG-02 check of N8.
- [x] **8. Users.** BUG-08 and BUG-09.
  *Done when:* the tests pass; page 2 of both user lists is right; O14 passes.
- [x] **9. New-ticket form.** BUG-01 and BUG-04. Needs task 8 for O12.
  *Done when:* the rule test passes; O1 and O12 pass.
- [x] **10. Opening tickets and comments.** BUG-05, BUG-06 and BUG-07.
  *Done when:* the `GetTask` tests pass; O10 and O13 pass.
- [x] **11. Two administrators and one AI thread.** BUG-11 and BUG-12.
  *Done when:* two calls at once leave one open draft and both replies, and a draft sent meanwhile is unchanged.
- [x] **12. Sending a draft.** BUG-10 and BUG-13.
  *Done when:* the tests pass; N9 and N10 pass.
- [x] **13. AI panel messages and refresh.** BUG-14 and BUG-15.
  *Done when:* the helper test passes; N7 and N8 pass.
- [x] **14. Rejecting a proposal.** BUG-16.
  *Done when:* the test passes; N11 passes.
- [ ] **15. Final run (no pull request).** Sets O and N on a fresh test site.
  *Done when:* the acceptance criteria of section 15 hold.

Among tasks 7 to 14, only 9 needs another one (8). To avoid merge conflicts, do not work at the same time on 7, 8 and 9 (`TicketFormRules.cs`), on 11, 12 and 13 (the AI files), or on 10 and 13 (`TicketEditControl.razor`).

## 15. Acceptance criteria and open questions

**Accepted when**

- [ ] A fresh agent session, given only the playbook, starts the site, creates the users and runs both sets without asking anything, provided that the AI key and the `TestSiteAi` settings are filled in.
- [ ] Set O: every scenario passes, except O9, which is recorded.
- [ ] Set N: no FAIL, and at most 2 AI VARIANCE.
- [ ] At least 3 customers and 3 administrators were signed in at the same time in each set.
- [ ] `dotnet test` passes, including a test for each bug marked "xUnit".
- [ ] With default settings, and in Production, a POST to `/dev/test-accounts` creates nothing.
- [ ] The developer's own site has the same tickets and users as before.
- [ ] The report contains no password and no key.

**Open questions**

1. **Last save wins (O9).** With several administrators, one can undo another's change to the description, priority, dates or tags without noticing. Should a later plan add conflict detection to these fields?
2. **Fixed accounts on a hosted site.** If a hosted site is ever set to the Development environment, today's code creates a Super Administrator whose password is in this public repository. Should `DevTestAccounts:Enabled` move out of `appsettings.Development.json` into the AppHost, so that only a local Aspire run creates them?
3. **AI provider and model.** Which values go into `TestSiteAi`, and is 60 turns a run an acceptable cost? The two runs on the temporary site used `gemini-3.5-flash-lite` and about 15 to 17 turns each.
4. **AI wording for customers in distress or in other languages** is not tested here. Is that wanted later?
