<div align="center">

# ADefHelpDesk

**The open source help desk that answers from your own help pages, and hands over to your team when it can't.**

[![Version 6](https://img.shields.io/badge/version-6-b34700?style=for-the-badge)](#whats-in-version-6)
[![.NET 11](https://img.shields.io/badge/.NET-11-512bd4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Blazor](https://img.shields.io/badge/Blazor-Server-5c2d91?style=for-the-badge&logo=blazor&logoColor=white)](https://dotnet.microsoft.com/apps/aspnet/web-apps/blazor)
[![Aspire](https://img.shields.io/badge/runs%20on-Aspire-1f6feb?style=for-the-badge)](https://aspire.dev)

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FADefWebserver%2FADefHelpDesk%2Fmain%2Fazuredeploy.json)

[Website](https://adefhelpdesk.com) · [Customer guide](ADefHelpDeskWebApp/wwwroot/help/customer-guide.md) · [Administrator guide](ADefHelpDeskWebApp/wwwroot/help/administrator-guide.md) · [Run it locally](#run-it-locally)

<img src="https://adefhelpdesk.com/uploads/help6/customer-answer.png" width="820" alt="A customer asks how to reset a password. The AI assistant answers with numbered steps and shows the help page it used.">

</div>

## What's in version 6

| Feature | What it does |
| --- | --- |
| 💬 **AI answers** | Customers ask in plain words. The assistant answers only from the knowledgebase pages you mark for customers. |
| 🎫 **Always a ticket** | Every question becomes a ticket. If the answer solves it, the ticket closes. If not, it goes to the right team with the whole conversation. |
| ✍️ **Staff stay in charge** | Staff tell the AI the answer in rough notes. It drafts the email and suggests a help page. Nothing is sent or published until a person approves it. |
| 🖱️ **Help on the page** | With the customer's consent, the assistant can point at controls and fill in fields on the sites you list. |
| 🔌 **MCP and REST API** | Use the help desk from AI apps that support MCP, or connect other programs through the API. |
| 🔑 **Your choice of AI** | OpenAI, Azure OpenAI, Anthropic, or another service that speaks the OpenAI API. |

The AI is optional. With it off, you have a complete ticket system with roles, tags, file attachments, email and reports.

<table>
  <tr>
    <td width="50%"><img src="https://adefhelpdesk.com/uploads/help6/admin-tickets.png" alt="The ticket list with status, priority and assigned team"></td>
    <td width="50%"><img src="https://adefhelpdesk.com/uploads/help6/admin-proposals.png" alt="A suggested knowledgebase change, with the current and proposed page side by side"></td>
  </tr>
  <tr>
    <td align="center"><b>Every ticket in one place</b></td>
    <td align="center"><b>Review what the AI suggests</b></td>
  </tr>
</table>

## Guides and videos

<table>
  <tr>
    <td width="33%"><a href="https://youtu.be/EqYAjiQIxBo"><img src="https://adefhelpdesk.com/uploads/help6/ADefHelpDesk-Sizzle-Reel.jpg" alt="Watch the 30-second overview on YouTube"></a></td>
    <td width="33%"><a href="https://youtu.be/UTqwdtt7qXg"><img src="https://adefhelpdesk.com/uploads/help6/ADefHelpDesk-Customer-Guide.jpg" alt="Watch the customer guide on YouTube"></a></td>
    <td width="33%"><a href="https://youtu.be/sZviapruHuw"><img src="https://adefhelpdesk.com/uploads/help6/ADefHelpDesk-Administrator-Guide.jpg" alt="Watch the administrator guide on YouTube"></a></td>
  </tr>
  <tr>
    <td align="center"><b>▶ Overview (30 sec)</b></td>
    <td align="center"><b>▶ Customer guide (5 min)</b></td>
    <td align="center"><b>▶ Administrator guide (9 min)</b></td>
  </tr>
</table>

| Guide | Video | What it covers |
| --- | --- | --- |
| [Customer guide](ADefHelpDeskWebApp/wwwroot/help/customer-guide.md) | [Watch (5 min)](https://youtu.be/UTqwdtt7qXg) | Ask for help, follow your tickets and reply to the support team |
| [Administrator guide](ADefHelpDeskWebApp/wwwroot/help/administrator-guide.md) | [Watch (9 min)](https://youtu.be/sZviapruHuw) | Set up the help desk, work on tickets and run the AI assistant |
| [Installing on your own server](Docs/Installing.md) | | Windows Server with IIS and SQL Server |
| [Configuration](Docs/Configuration.md) | | Log storage, proxies, AI providers, MCP, screen help and test accounts |
| [Upgrading](Docs/Upgrading.md) | | For existing sites: the steps and the breaking changes |
| [API and integrations](Docs/Integrations.md) | | Call the REST API, with an example, and articles on connecting other programs |
| [Data dictionary](Docs/DataDictionary.md) | | What each database table holds |

Short on time? [Watch the 30-second overview](https://youtu.be/EqYAjiQIxBo). The guides and their videos are also on every site, under **Help** in the top menu.

## Deploy to Azure

Select **Deploy to Azure** at the top of this page and fill in the form. The template creates the web app, the SQL database and the storage account for the logs. The form also asks for a **setup code**: choose one of at least 12 characters, not counting spaces at the start and the end. When the deployment is finished, open your site. The wizard creates the database tables, asks for the setup code and then creates your administrator account.

To use your own Windows server instead, see [Installing on your own server](Docs/Installing.md).

## Run it locally

[Aspire](https://aspire.dev) starts the web app together with a SQL Server container and the Azurite storage emulator. You need:

- The [.NET 11 SDK](https://dotnet.microsoft.com/download)
- The [Aspire CLI](https://aspire.dev/get-started/install-cli/)
- One container runtime:

| Runtime | Works on | Notes |
| --- | --- | --- |
| [WSLc](https://learn.microsoft.com/windows/wsl/tutorials/wsl-containers) | Windows | Built into WSL, so there is no separate container engine to install. Needs WSLc 3.0.4.0 or later. |
| [Docker Desktop](https://www.docker.com/products/docker-desktop/) | Windows, macOS, Linux | Also needed to run the tests |
| [Podman](https://podman.io/) | Windows, macOS, Linux | |

Then start it from the root of the repository:

```
aspire start --apphost AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj
```

Open the `web` resource from the Aspire dashboard. On the first run, the wizard creates the database tables and the administrator account. Your data is kept in the container volumes `adefhelpdesk-sql-data` and `adefhelpdesk-storage-data`.

<details>
<summary><b>Using WSLc on Windows 11</b></summary>

<br>

Get the latest WSL, then check the WSLc version:

```powershell
wsl --update
```

```powershell
wslc version
```

If Docker or Podman is also installed, Aspire picks those first. To use WSLc, set this in the same terminal before you run `aspire start`:

```powershell
$env:ASPIRE_CONTAINER_RUNTIME = "wslc"
```

Run Aspire from Windows, not from inside a Linux WSL distribution. `aspire doctor` shows which runtime it found. See the [Aspire prerequisites](https://aspire.dev/get-started/prerequisites/) for the current limits.

</details>

### Run the tests

```
dotnet test
```

The tests start their own SQL Server and Azurite containers and need Docker. No test calls a real AI provider.

## Also see

[More Powerful than AI RAG: Building Lightweight Knowledge Graphs](https://blazorhelpwebsite.com/ViewBlogPost/20086).

## License

See [LICENSE](LICENSE).
