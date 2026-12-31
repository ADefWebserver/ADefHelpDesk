# Azure playbook: scenarios

What to test on a clone, on a fresh site and on the live site. How to get there is in the [Azure playbook](Azure-Playbook.md).

Results: **PASS**, **FAIL**, **AI VARIANCE** (the AI chose another reasonable answer), **BLOCKED** (could not be tested, with the reason). A report has one line for each scenario: result, ticket number, what was seen. All text is invented and starts with `[AZTEST]`.

## Test users

All addresses are `<owner-mailbox>+<user>@<owner-domain>`. `t-admin` creates the others in **User Manager** (`/usermanager`), with random passwords kept in `TestResults/azure/users.json`.

| User | Rights |
|---|---|
| `t-admin`, `t-admin2` | Super Administrator |
| `t-staff` | Roles "Test Support" and "Test General" |
| `t-staff2` | Roles "Test Support" and "Test Billing" |
| `t-cust01` to `t-cust12` | None |
| `t-self1` | Registers on the site |

Each user needs a browser session of their own. The site allows 20 sign-ins a minute for each IP address.

## Set U: the upgrade

| ID | Who | Do | Check |
|---|---|---|---|
| U1 | Agent | Open the clone before deploying. Sign in as `t-admin` | Probe 404 and 401. Tickets are there; an old attachment opens |
| U2 | `t-admin` | Clone only: create a ticket with an attachment. Change one word of `SystemFiles/Email-User-NewTask.txt` through Kudu | Both are there |
| U3 | Agent | Note the row counts (`Get-SiteState.ps1`), then deploy | The changed word is still there; attachments are complete |
| U4 | Visitor | Open `/` | "You must be an administrator to upgrade the system." The API answers 503 |
| U5 | `t-admin` | Clone only: `LogTables` names an account that does not exist. **Start upgrade** | A clear message. The database version is unchanged |
| U6 | `t-admin` / Owner | Right log storage. **Start upgrade** | All scripts run, all log rows are copied |
| U7 | Agent | Clone only: restart the site during the log copy | It continues; no row twice. BLOCKED when the copy is too quick |
| U8 | `t-admin` / Owner | Look at **Finish the upgrade** | Disabled until the backup box is ticked |
| U9 | `t-admin` / Owner | Tick the box, **Finish the upgrade** | Probe 200 and 401 |
| U10 | Agent | Compare the row counts; open 3 old tickets and attachments | Equal |
| U11 | `t-admin` / Owner | Look at **Next Generation App**, **Email**, **Roles**, **Tags** | The mode is off; the others are unchanged |
| U12 | Agent | Clone only: go back to version 5, upgrade again with a new `-LogTablePrefix` | Both work. Note the time |

Live site: U1, U3, U4, U6, U8, U9, U10, U11.

## Set F: a fresh install

| ID | Who | Do | Check |
|---|---|---|---|
| F1 | Agent | Deploy `azuredeploy.json` into an empty resource group | Succeeds; `siteUrl` opens |
| F2 | Agent | Probe before the first visit | 200 and 503 |
| F3 | Visitor | Open `/` | The scripts run to the end without a question |
| F4 | Agent | Create the administrator with a wrong setup code, then with the right one | Refused, then created |
| F5 | Visitor | Open `/` in a second browser | The normal page |
| F6 | Administrator | `/systemlogs` | Shows entries |
| F7 | Owner | `/emailadmin`: enter the mail server, **Secure connection (TLS)** Yes, the password. **Update**, then **Send Test Email** | The email arrives at the from-address |
| F8 | Agent | Restart the site | Settings and sign-in still work |
| F9 | Owner | The **Deploy to Azure** button, when the template is on `main` | The form asks for `setupCode` |

## Sets O and N: both ticket modes

Use sets O (ticket form, mode off) and N (AI chat, mode on) of the [local testing plan](Local-End-to-End-Testing-Plan.md#8-scenarios), with these changes:

| There | Here |
|---|---|
| `cust01`, `staff`, ... | `t-cust01`, `t-staff`, ... |
| Accounts from the test endpoint | **User Manager** |
| Desktop Support, Billing, General | Test Support, Test Billing, Test General |
| Mailpit | The owner's mailbox: search `to:<+ address> newer_than:1d`, up to 5 minutes, also in spam |
| P2, P4 | Set F, F7. The upload folder stays as it is |
| `https://localhost:<port>` | The public address of the site |
| Clone: other tickets exist | Compare only `[AZTEST]` tickets |

At most 60 AI answers for each site.

## Set X: only on Azure

| ID | Mode | Do | Check |
|---|---|---|---|
| X1 | Form | **Application Settings**: allow uploads for all. `t-cust01` attaches a 5 MB file, `t-staff` downloads it | Same hash. `/Files/<name>` answers 404 |
| X2 | Form | Fresh site: attachments in Azure Storage, upload, download | Works; the container is private |
| X3 | Form | Restart the site while a ticket is open | The page reconnects or asks to reload. Nothing saved is lost |
| X4 | AI | Restart the site while the AI answers | The question is kept. **Try again** works after about 2 minutes |
| X5 | AI | Fresh site: Owner sets a wrong `Ai__ApiKey`. `t-cust02` asks, then tries again | The second failure sends the ticket to the team |
| X6 | AI | Leave the site alone for 30 minutes, then **Send to the team** | The email arrives within 5 minutes |
| X7 | Both | Mode on, off, on | The home page changes each time; no ticket is lost |

## Set L: the live site after the upgrade

First the owner tells all Super Administrators and all teams: new tickets are emailed to Super Administrators, and the AI may choose any team.

| ID | Who | Do | Check |
|---|---|---|---|
| L1 | `t-cust01`, `t-staff` | Create a ticket; **Save and Email**; reply | Statuses and emails are right |
| L2 | Visitor | Open `/` | The ticket form |
| L3 | Owner, `t-admin` | Owner enters the AI key. `t-admin` creates the role "Test General" ("AZTEST deployment questions"), makes it the catch-all, adds `t-staff`, writes one **Customer** page, sets provider, model and site address | All five checks pass |
| L4 | `t-cust02` | Mode on. Ask what the page answers; **That solved it** | Answer with a source; Resolved |
| L5 | `t-cust02`, `t-staff` | Ask an "AZTEST deployment question"; **Send to the team**; answer from the AI tab | The ticket went to "Test General"; one email; Resolved |
| L6 | `t-admin` | No conversation is open. Mode off | The ticket form is back |
| L7 | Owner, `t-admin` | Cancel the `[AZTEST]` tickets; delete the test page; make a real role the catch-all; delete "Test General" and the test users, `t-admin` last by the owner | No test user is left |
| L8 | Owner | Set a spending limit at the AI provider. Mode on for good, if wanted | The question box; the privacy page names the provider |
