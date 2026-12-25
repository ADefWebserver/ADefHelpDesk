# ADefHelpDesk
[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FADefWebserver%2FADefHelpDesk%2Fmain%2Fazuredeploy.json) 

#### [Installing ADefHelpdesk on Microsoft Azure (Deploy To Azure Button Method)](https://adefhelpdesk.com/ViewBlogPost/5)

## [ADefHelpDesk.com ](https://ADefHelpDesk.com) / [Documentation](https://www.adefwebserver.com/ADefHelpDeskDocumentation/)

## Running locally

The solution uses [Aspire](https://aspire.dev) to run the web app together with a SQL Server container. You need the .NET 11 SDK, the [Aspire CLI](https://aspire.dev/get-started/install-cli/) and Docker Desktop (or Podman).

```
aspire start --apphost AdefHelpDesk.AppHost/AdefHelpDesk.AppHost.csproj
```

Open the `web` resource from the Aspire dashboard. On first run the install wizard creates the database tables and the administrator account. Data is kept in the `adefhelpdesk-sql-data` Docker volume.

## Also see: [More Powerful than AI RAG: Building Lightweight Knowledge Graphs](https://blazorhelpwebsite.com/ViewBlogPost/20086)

![image](https://github.com/user-attachments/assets/7a4e606c-e4cd-4d3a-8a67-1bf670a67b0d)

