# Configuration

Reference for running and setting up ADefHelpDesk. For everyday use, see the [customer guide](../ADefHelpDeskWebApp/wwwroot/help/customer-guide.md) and the [administrator guide](../ADefHelpDeskWebApp/wwwroot/help/administrator-guide.md).

## Log storage

All logs live in **Azure Table Storage**. The SQL database holds none. You need storage before you install:

| Where you run | What to use |
|---|---|
| Azure, with the Deploy to Azure button | Nothing to do: the template creates a storage account and sets `ConnectionStrings:LogTables`. |
| Your own server | An Azure Storage account, or [Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite), the free emulator. Start Azurite with `docker run -d -p 10002:10002 -v azurite:/data mcr.microsoft.com/azure-storage/azurite azurite-table --tableHost 0.0.0.0 -l /data`, then enter `UseDevelopmentStorage=true` in the wizard. |
| Locally with Aspire | Nothing to do. |

The connection can come from host configuration (`ConnectionStrings:LogTables`, in which case the wizard does not ask) or be typed into the wizard, which saves it in the database. Several sites can share one storage account by giving each a different `LogTablePrefix` (letters and digits).

## Behind a proxy

Plain HTTP is now redirected to HTTPS. If a proxy or load balancer handles HTTPS for the site, set `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks` to its address. Without it the site sees every request as HTTP, which can cause an endless redirect, and the sign-in limits treat all visitors as one address. On Azure App Service for Linux, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED` to `true` instead.

Links in emails use the site's public address from **Administration, Next Generation App**, when it is set. Set it even when you do not use that mode.

To protect the very first start of a new site, set `Setup:Code` in host configuration: the install wizard then asks for that code before it creates the administrator. The Deploy to Azure template asks for the code and sets it for you, as the app setting `Setup__Code`. The template refuses a code that is too short without its outer spaces. If you set the code by hand on Azure App Service, check that it is not blank: App Service stores a value of only spaces as empty, and the wizard then asks for no code. On other hosts a code of only spaces blocks the wizard until you set a real one.

## Next Generation App mode (optional)

A Super Administrator can turn this on under **Administration, Next Generation App**. A signed-in customer then sees one box, "How can we help you today?", and an AI answers from the knowledgebase. A ticket is always created. If the answer solves it, the ticket is closed; if not, it goes to the right team, staff tell the AI the answer in the ticket's **AI** tab, and approve the email and any new help page. With the mode off, the ticket form works as before.

Before the mode can be turned on you need: an AI connection that passed **Test** (OpenAI, Azure OpenAI or Anthropic), one catch-all role with a member, SMTP settings, the site's public address, and working log storage. Add knowledgebase pages first: the AI answers only from pages marked **Customer**.

The AI key can be kept out of the database by setting `Ai:ApiKey` in host configuration.

**Another service that speaks the OpenAI API:** choose the provider **OpenAI** and fill in **Endpoint (optional)** with the service's https address. This was tested with Google Gemini (`https://generativelanguage.googleapis.com/v1beta/openai/`): the help desk sends back the extra data Gemini attaches to each tool call, which Gemini requires.

## MCP

Customers and staff can use the help desk from AI tools that support MCP, with a personal access token (**MCP Tokens** in the menu, where **Copy instructions** gives the text to paste into the AI tool). Each endpoint has its own switch: `/mcp/customer` and `/mcp/admin`. Tools that can only sign in with OAuth cannot connect.

There are three kinds of token: customer tools, administrator tools (tickets and the knowledgebase) and, for Super Administrators only, administrator and management tools (also users, roles, settings, API accounts and system files). Use the second kind for an AI app that reads tickets, because ticket text is written by customers and could try to give the app instructions.

## Screen help on another website

With the customer's recorded consent, the AI can point at and operate pages, only on sites listed in the knowledgebase. To list a site, a Super Administrator creates a **Customer** page that explains how to use the site and enters the site's address (exact origin, such as `https://shop.example.com`) on that page.

The owner of the site then:

1. Adds one line to the site's pages:

   ```html
   <script src="https://<your-help-desk>/js/screen-help-client.js" defer></script>
   ```

2. Marks the controls the AI may see and use with `data-ai-id`, for example `<a href="/orders" data-ai-id="orders-link">Orders</a>` or `<input name="city" data-ai-id="city-field">`. Do not mark password fields or buttons that delete. Add `data-ai-use="highlight"` to a control that the AI may point at but never use, such as a button that saves, sends or pays.
3. If the site has a Content Security Policy, allows the help desk's address in `script-src` and `connect-src`.

**A site that cannot load scripts from elsewhere** can serve its own copies of `screen-help-client.js` and `page-tools.js`, in the same folder, and name the help desk. Only `connect-src` then needs the help desk's address. Replace both copies when the help desk is updated.

```html
<script src="/js/screen-help-client.js" data-help-desk="https://<your-help-desk>" defer></script>
```

**A site that is an app**, which changes pages without loading them and holds the user's own work, can set `<html data-ai-mode="app">`:

| | Normal | `data-ai-mode="app"` |
|---|---|---|
| The AI gets | The page title, the path, all headings | No title, only the first part of the path, only headings with `data-ai-heading` |
| Moving to a page | Loads the address | Clicks the link |
| Filling in a field that has text | Replaces the text | Refused |
| While a dialog (`role="dialog"`) is open | Everything marked can be used | Only what is in the topmost dialog |
| A link, or a control with `data-ai-leaves`, while there is unsaved text | Used | Refused |

The app must say when text is saved, right after the save has **worked**. Until then the AI cannot leave the page:

```js
window.adhdPageTools.saved();            // everything on the page is saved
window.adhdPageTools.saved('#dialog');   // only the fields inside this element (or CSS selector)
```

Load `page-tools.js` with the page in this mode, because it notices only the typing that happens after it was loaded. What a field holds is never sent.

Nothing happens on the site until a customer allows help in the chat, opens the site from the link the chat shows, and chooses **Allow** in the question on the page. The question is there because anyone can send such a link: the chat behind it would see and use the page. Screen help does not run while the page is shown inside a frame. Taking the site's address off its knowledgebase page stops any running session at once.

**A site that opens the help desk in a window** can get the help in the page the customer came from, without a second tab. The chat asks the page that opened it, and after the customer's **Allow** in the chat it hands over the code with `postMessage`. There is no second question on the page. Without an answer, the chat shows the link as usual.

```js
const helpDesk = 'https://<your-help-desk>';   // exact address, without a slash at the end
let helpWindow = null;

// In the click event of your help button. Without "noopener": the window must know who opened it
function openHelpDesk() { helpWindow = window.open(helpDesk, 'help-desk', 'width=480,height=760'); }

window.addEventListener('message', (e) => {
    const m = e.data;
    if (e.origin !== helpDesk || !helpWindow || e.source !== helpWindow || !m || m.v !== 1 || !window.adhdScreenHelp) { return; }
    if (m.type === 'adhd-help-hello') {
        e.source.postMessage({ type: 'adhd-help-ready', v: 1, id: m.id }, helpDesk);
    } else if (m.type === 'adhd-help-pair') {
        window.adhdScreenHelp.connect(m.code).then((ok) => e.source.postMessage({ type: 'adhd-help-paired', v: 1, id: m.id, ok }, helpDesk));
    }
});
```

Send the `id` back: the chat ignores an answer without it. Keep both checks, of the address and of the window: `connect()` does not ask the customer, so it must only get a code that comes from the help desk. The site must be listed in the knowledgebase, and a `Cross-Origin-Opener-Policy` header on either site can cut the connection between the two windows.

If the help desk runs behind a proxy, set `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks` so that the customer's own IP address is recorded with a consent, not the proxy's.

## Local test accounts

When the app runs in the **Development** environment (as it does under Aspire) and `DevTestAccounts:Enabled` is `true` in `appsettings.Development.json`, three accounts are created after the install or upgrade finishes, so that a developer or an AI coding agent can sign in on the normal sign-in page and test every screen:

| Account | Who |
| --- | --- |
| `admin@adefhelpdesk.test` | Super Administrator |
| `staff@adefhelpdesk.test` | Staff, member of the role "Desktop Support" (created if missing) |
| `customer@adefhelpdesk.test` | Customer |

The passwords are in `appsettings.Development.json`. Existing accounts are never changed. Nothing is created in any other environment, whatever the setting says. To stop it, set `DevTestAccounts:Enabled` to `false`; to remove the accounts, delete them in **User Manager**.
