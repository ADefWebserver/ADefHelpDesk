# API and integrations

Other programs can create, find and update tickets through the REST API. Everything they do can still be managed from the help desk. For AI apps that support MCP, see [MCP](Configuration.md#mcp) instead.

## Get access

1. As a Super Administrator, open **Administration**, then **API Security**, and select **Add**.
2. Enter a user name and a password of at least 16 characters. Copy the password: it can't be shown later.
3. Under **API Permissions**, choose only the methods the program needs, and tick **Active**.
4. Note the address and the Application GUID on the **Connection Information** tab, and save.

## Where the methods are described

| Address on your site | What it is |
| --- | --- |
| `/scalar/v1` | The API reference, where you can also try the methods |
| `/openapi/v1.json` | The OpenAPI document. Tools such as [NSwag](https://learn.microsoft.com/aspnet/core/tutorials/getting-started-with-nswag) and [Kiota](https://learn.microsoft.com/openapi/kiota/overview) turn it into client code. |

## Example

First get a token, then send it with every call. This PowerShell example lists the ten newest tickets with the status **New**:

```powershell
$site = "https://help.example.com"

$login = @{
    userName        = "YOUR-API-USER"
    password        = "YOUR-API-PASSWORD"
    applicationGUID = "YOUR-APPLICATION-GUID"
} | ConvertTo-Json

$token = Invoke-RestMethod "$site/api/V1/GetAuthToken" -Method Post -Body $login -ContentType "application/json"

$search = @{
    status      = "New"
    sortField   = "createdDate"
    sortOrder   = "desc"
    rowsPerPage = 10
    pageNumber  = 1
} | ConvertTo-Json

$result = Invoke-RestMethod "$site/api/V1/SearchTasks" -Method Post -Body $search -ContentType "application/json" `
    -Headers @{ Authorization = "Bearer $token" }

$result.taskList | Select-Object taskId, status, description
```

Good to know:

- A token is valid for one hour. When a call answers 401, get a new one.
- `CreateTask`, `UpdateTask` and `CreateUpdateTaskDetail` take form data, not JSON, because they can carry a file. One file fits in each call.
- In the API, a ticket is called a **task**, and a comment or work item is a **task detail**.
- `GetTask` returns `estimatedStart` and `estimatedCompletion` with their time. `SearchTasks` returns only their date.
- Send `sendEmails` as `false` with `CreateTask` to create a ticket without sending emails.

## Articles

Step-by-step articles about connecting other programs. They were written in 2018 and 2019 for older versions, so the ideas still apply but some details have changed.

| Article | What it shows |
| --- | --- |
| [Calling a REST API from .NET Core, including uploading files](https://lightswitchhelpwebsite.azurewebsites.net/ViewBlogPost/480) | A web application that creates tickets with attachments |
| [Retrieve emails using Azure Functions and create help desk tickets](https://lightswitchhelpwebsite.azurewebsites.net/ViewBlogPost/481) | Turns the messages in a mailbox into tickets |
| [Creating a Microsoft Flow custom connector](https://lightswitchhelpwebsite.azurewebsites.net/ViewBlogPost/482) | Searches tickets from Microsoft Flow, now called Power Automate |
| [Creating a bot using ChoiceFlow](https://aihelpwebsite.com/ViewBlogPost/4) | A chat bot that searches tickets. The Bot Framework it uses has been retired. |
| [Calling a custom service from Dynamics 365 Virtual Agent](https://aihelpwebsite.com/ViewBlogPost/3) | A virtual agent that looks up tickets. The product is now part of Copilot Studio. |

When you follow them with version 6:

- Where an article opens `/swagger`, use `/scalar/v1`.
- Get the token with a POST and the password in the body, as in the example above, not in the address.
- See [Breaking changes](Upgrading.md#breaking-changes) for the rest.
