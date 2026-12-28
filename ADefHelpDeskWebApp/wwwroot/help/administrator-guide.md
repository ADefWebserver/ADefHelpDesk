# Administrator guide

How to set up ADefHelpDesk, work on tickets and run the AI assistant.

**On this page**

- [Who can do what](#who-can-do-what)
- [Install](#install)
- [First setup, in order](#first-setup-in-order)
- [Work on tickets](#work-on-tickets)
- [Work on AI tickets](#work-on-ai-tickets)
- [Users](#users)
- [Roles](#roles)
- [Tags](#tags)
- [Application settings](#application-settings)
- [Email](#email)
- [Who gets an email](#who-gets-an-email)
- [Knowledgebase](#knowledgebase)
- [Turn on the AI assistant](#turn-on-the-ai-assistant)
- [MCP and the API](#mcp-and-the-api)
- [System files](#system-files)
- [Logs and reports](#logs-and-reports)
- [Problems and fixes](#problems-and-fixes)

## Who can do what

| Person | How they get it | What they can do |
| --- | --- | --- |
| Customer | Any account without a role | Create tickets, see and reply to their own |
| Staff | An account with at least one role | See all tickets, work on them, read the knowledgebase and reports |
| Super Administrator | **Is SuperUser** is ticked on the account | Everything staff can do, plus the **Administration** menu |

## Install

You need a SQL Server database and storage for the logs: an Azure Storage account, or Azurite, the free emulator. The [README on GitHub](https://github.com/ADefWebserver/ADefHelpDesk#readme) covers deploying to Azure and links to the pages on installing on your own Windows server, configuration and upgrading.

Open the site after you deploy it. The wizard starts by itself.

1. Enter the storage connection string and select **Continue**. If your host configuration already supplies it, the wizard skips this and shows **[Click Here To Continue]**.

   ![The first step of the install wizard, for log storage](https://adefhelpdesk.com/uploads/help6/admin-install-storage.png)

2. When the database is ready, create the administrator. Use an email address as the username. The password needs at least 12 characters.

   ![The second step, creating the administrator account](https://adefhelpdesk.com/uploads/help6/admin-install-account.png)

**Do this right after you deploy.** Until the administrator exists, anyone who opens the site can create it. To prevent that, set `Setup:Code` in the host configuration first. The wizard then asks for the code.

## First setup, in order

1. Set up [Email](#email) and send a test message.
2. Check [Application settings](#application-settings), above all who may register and upload files.
3. Add a [role](#roles) for each team.
4. Add your staff under [Users](#users) and give each a role.
5. Add [tags](#tags) if you want tickets sorted by topic.
6. If you want AI answers, write [knowledgebase](#knowledgebase) pages, then [turn on the AI assistant](#turn-on-the-ai-assistant).

## Work on tickets

### Find a ticket

Select **Existing Tickets**. You start with **My departments**: tickets assigned to your roles, and tickets assigned to nobody. Select **All tickets** to see the rest.

![The ticket list showing all tickets](https://adefhelpdesk.com/uploads/help6/admin-tickets.png)

Search by number or text. The boxes under the column titles and the tags on the right narrow the list further. Select **Search** to apply them and **Clear** to remove them.

- Text is looked for in the ticket's title, not in its comments.
- A date in **Due** or **Created** shows tickets from that day on.
- If you tick several tags, you see tickets with any of them.
- Select a column title to sort. Your last search is remembered.

### Update a ticket

Select the ticket number. On the **Info** tab you can change the status, priority, assigned role, due date and estimates. The **Tags** tab inside it sorts the ticket by topic. Select **Save** when you are done.

![A ticket opened by staff, with fields that can be changed](https://adefhelpdesk.com/uploads/help6/admin-ticket-info.png)

When you assign a ticket to another role, the members of that role get an email.

To change who the ticket is for, select **[Clear User]**, then **[Set User]** to choose an account, or type a name and email address. For an account, emails go to the address in its profile.

**Delete** removes the ticket for good. To keep the history, set the status to **Resolved** or **Cancelled** instead.

### Comments

The **Comments** tab holds the conversation. Select **Add** to write one.

![The Comments tab as staff see it](https://adefhelpdesk.com/uploads/help6/admin-ticket-comments.png)

![A new comment, with the Visible to requester box and two save buttons](https://adefhelpdesk.com/uploads/help6/admin-ticket-reply.png)

- **Visible to requester** is ticked for you. Clear it to write a note only staff can see.
- **Save** stores the comment without an email.
- **Save and Email** also emails the customer. A note that only staff can see is never sent.
- Open a comment to correct it, or select **Delete** in it to remove it.
- An email added as an `.eml` file is shown in the comment, with its attachments.

### Work and Logs

- **Work** records what was done, with a start and stop time. Customers don't see it.
- **Logs** shows what happened to the ticket and when.

### Create a ticket for someone

Select the logo to open the home page. Select **[Clear User]**, then **[Set User]** to choose the customer, or type their name and email address. The **Ticket Details** tab sets the status, role and estimates.

![The Ticket Details tab of the new ticket form](https://adefhelpdesk.com/uploads/help6/admin-new-ticket.png)

While the AI assistant is on, the home page shows the question box to everyone, so this form is not available there.

## Work on AI tickets

A ticket marked **AI follows up** started as a conversation the AI could not finish. Open it and select the **AI** tab. It shows what the customer was told and how the AI searched.

![The AI tab with the conversation the customer had](https://adefhelpdesk.com/uploads/help6/admin-ai-tab.png)

1. Under **Teach the AI**, write what the answer is. Plain notes are enough, and customers never see them. You can attach up to 5 files.
2. Select **Send to AI**. It writes an email to the customer, and suggests a change to the knowledgebase if that would help next time.
3. Read the email and correct it if needed. Choose whether it is sent as the AI or as you, and whether the ticket is resolved.
4. Select **Send**. Nothing is sent before that.

![The email the AI wrote, ready to check and send](https://adefhelpdesk.com/uploads/help6/admin-ai-draft.png)

Suggested changes wait under **Proposals**. You see the page now and the page as proposed. Select **Apply**, **Edit first** or **Reject**.

![A proposal with the current page and the proposed page side by side](https://adefhelpdesk.com/uploads/help6/admin-proposals.png)

Applying needs a Super Administrator, or a member of a role with **Can approve knowledgebase changes**.

## Users

Open **Administration**, then **User Manager**.

![The User Manager list](https://adefhelpdesk.com/uploads/help6/admin-users.png)

- Select **Add User** to create an account, or the pencil to edit one. Use an email address as the username.
- A username can't be changed later. You can't delete your own account.
- To reset a password, type a new one in the **Password** box and save.
- On the **Roles** tab, choose a role and select **Add Role**. This makes the person staff.
- Tick **Is SuperUser** only for people who run the help desk.

![The Roles tab of a user](https://adefhelpdesk.com/uploads/help6/admin-user-roles.png)

## Roles

A role is a team that receives tickets. Open **Administration**, then **Roles**.

![Two roles with the description of the tickets they receive](https://adefhelpdesk.com/uploads/help6/admin-roles.png)

- **Which tickets go here** tells the AI which team should get a ticket. Write it in plain language.
- **Suggest replies on comments** lets the AI suggest a reply when a customer comments.
- **Can approve knowledgebase changes** lets members edit pages and apply proposals.
- **Catch-all** marks the one role that gets tickets no other role fits.

Select **Save** on each role you change. If two descriptions overlap, **Check for conflicts** has the AI compare them and suggest better wording. Nothing changes until you save the last step.

Before you delete a role, give its tickets to another role and remove it from its members in **User Manager**. A role with members can't be deleted, and neither can the catch-all role.

## Tags

Tags sort tickets by topic. Open **Administration**, then **Tags**.

![The tag tree with the tag Printer selected for editing](https://adefhelpdesk.com/uploads/help6/admin-tags.png)

Select a tag to edit it, or **New** to add one. **Node Parent** puts it under another tag.

- **Selectable** lets people tick it. Turn it off for headings.
- **Requester Visible** shows it to customers. Turn it off for tags only staff use.

Tags can be nested as deep as you like. Moving a tag keeps it on its tickets. Deleting a tag takes it off its tickets, and the tags under it move up one level.

## Application settings

Open **Administration**, then **Application Settings**.

![The Application Settings page](https://adefhelpdesk.com/uploads/help6/admin-app-settings.png)

| Setting | What it does |
| --- | --- |
| Application Name | The name of your help desk |
| File Storage Type | Keeps uploaded files in a folder on the server or in Azure Storage. The site needs permission to read and write in the folder. |
| File Upload Permission | Who may add files: everyone, registered users or staff only |
| Allow User Registration | Shows **Register** so people can create their own account |
| Verified Registration | Emails a code that is asked for at the first login. Set up email first. |
| Google and Microsoft Client ID and Secret | Adds those sign-in buttons. Hold the pointer over the **i** for setup steps. |
| Application GUID | Identifies this help desk to programs that use [the API](#mcp-and-the-api). It can't be changed. |

## Email

Open **Administration**, then **Email**.

![The Email Administration page](https://adefhelpdesk.com/uploads/help6/admin-email.png)

1. Enter the SMTP server and port, such as `smtp.example.com:587`.
2. Choose the authentication. **Basic** and **NTLM** ask for a username and password.
3. Enter the address emails come from.
4. Select **Send Test Email**. It goes to the address in step 3. If it doesn't arrive, look in [System Logs](#logs-and-reports).

Also fill in **Site address** under **Next Generation App**, even if you don't use the AI. Links in emails use it.

### Who gets an email

| When | Who |
| --- | --- |
| A ticket is created with a role | The members of the role, and the customer |
| A ticket is created without a role | The Super Administrators, and the customer |
| A ticket is given to another role | The members of the new role |
| The customer adds a comment | The members of the ticket's role |
| Staff select **Save and Email** | The customer |

If the role has no members, the Super Administrators get the email instead. Staff don't get an email about their own change. Tickets that the AI handles have their own emails.

## Knowledgebase

The AI answers customers only from pages marked **Customer**. Select **Knowledgebase** in the top menu, then **+ New page**.

![Editing a knowledgebase page with a preview under it](https://adefhelpdesk.com/uploads/help6/admin-kb.png)

- **Path** is the folder and page name, such as `Email/Reset-your-password`.
- **Who can read it**: **Customer** pages are used in answers to customers. **Internal** pages are for staff.
- **Other names** are words customers use for the same thing. They help the AI find the page.
- **Page** is written in Markdown. Link to another page with `[[Folder/Page-name]]`.

Write one page for each question, with numbered steps. **History** shows older versions and can restore them.

Never put passwords or private details on a **Customer** page.

## Turn on the AI assistant

Open **Administration**, then **Next Generation App**. The list at the top shows what is still missing. **Fix** takes you to the right page.

![The Next Generation App page with every check passed](https://adefhelpdesk.com/uploads/help6/admin-ai-settings.png)

1. Choose a **Provider** and enter the **API key**. For another service that speaks the OpenAI API, choose OpenAI and fill in **Endpoint**. Then choose a **Model** from the list, which comes from the provider, and select **Save**. If the list does not load or your model is not in it, type its name.
2. Select **Test connection**. A connection that passes is saved. While the assistant is on, use this to try another model: customers keep the current one until the new one passes.
3. Fill in **Site address**, the address your customers type to open this help desk, and select **Save**. The **?** beside the check explains it and takes you to the box. Then complete the other checks.
4. Add **Customer** pages to the knowledgebase.
5. Select **Turn on**. The home page now asks customers **How can we help you today?**

Questions, conversations, matching pages and files that staff attach are sent to the provider. Customer names, email addresses and phone numbers are not added.

Other settings on this page:

| Setting | What it does |
| --- | --- |
| AI name | The name customers see in the chat and in emails |
| Answer new tickets | When off, the box only creates a ticket and sends it to a team |
| Weekly insights | Suggests pages that are missing, based on tickets the AI couldn't answer |
| Close idle conversations after | How long a conversation waits for the customer |
| AI replies per customer per day | Limits the use, and the cost, per customer |
| MCP for AI (screen help) | Lets the AI help on a page after the customer agrees. **Add this help desk** lists this site. |

**Turn off** brings back the ticket form. Tickets are kept.

## MCP and the API

**MCP** lets AI apps use the help desk. Turn on **Customer MCP** or **Administrator MCP** under **Next Generation App**. Each person then creates a token under **MCP Tokens** and selects **Copy instructions** next to it to get the text to paste into their AI app.

![The MCP Tokens page for a Super Administrator](https://adefhelpdesk.com/uploads/help6/admin-tokens.png)

Use **Administrator tools** for everyday ticket work. **Administrator and management tools** can also change users, roles and settings. Don't use that kind for an app that reads tickets, because customers write the ticket text and could try to give the app instructions.

**The API** lets other programs work with tickets and users. Open **API Security** and select **Add**.

![Adding an API account](https://adefhelpdesk.com/uploads/help6/admin-api.png)

Set a password of at least 16 characters and copy it, because it can't be shown later. Choose only the permissions the program needs under **API Permissions**, and tick **Active**. The **Connection Information** tab has the address and Application GUID. The API reference is on your site at `/scalar/v1`. The [README on GitHub](https://github.com/ADefWebserver/ADefHelpDesk#guides-and-videos) links to an example and to articles on connecting other programs.

## System files

**System Files** holds the text of the emails, the terms of use and the privacy statement. Select a file to view it. To change one, edit a copy on your computer and upload it with the same name.

![The list of system files](https://adefhelpdesk.com/uploads/help6/admin-files.png)

Keep the words in square brackets in the email files, such as `[strFullName]`. They are replaced when the email is sent. Keep a copy of your files: an upgrade can replace them.

## Logs and reports

**System Logs** shows emails sent, errors and API account changes. Filter by date, type or text.

| Types that start with | What they record |
| --- | --- |
| Email | Emails that were sent, and those that failed |
| File | Files that were deleted, or couldn't be read or written |
| Task | Tickets that couldn't be created, read, changed or deleted, and deleted comments |
| WebAPI Account | API accounts that were created, changed or deleted |

![System Logs with sent emails](https://adefhelpdesk.com/uploads/help6/admin-logs.png)

**Reports**, in the top menu, counts tickets, users, tags and roles, and shows tickets by status and by role.

![The Reports page with two charts](https://adefhelpdesk.com/uploads/help6/admin-reports.png)

## Problems and fixes

**Emails don't arrive.** Send a test under **Email**, then search System Logs for the type **Email-Error**.

**A person can't log in.** Five wrong passwords lock an account for 10 minutes. If they forgot it, set a new password in **User Manager**.

**A staff member doesn't see the staff menu.** Give them a role in **User Manager**, then ask them to reload the page.

**The AI says it couldn't find the answer.** Check that a page covers the question, that it is marked **Customer**, and that **Other names** has the words customers use.

**The AI can't be turned on.** Look for a cross in the list on **Next Generation App** and select **Fix**. Any change to the provider, model or key needs a new test.

**Links in emails go to the wrong address.** Correct **Site address** on **Next Generation App**.

---

[ADefHelpDesk website](https://adefhelpdesk.com) · [ADefHelpDesk on GitHub](https://github.com/ADefWebserver/ADefHelpDesk) · [Customer guide](customer-guide.md)
