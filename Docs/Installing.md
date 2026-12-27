# Installing on your own server

How to install ADefHelpDesk on Windows Server, or Windows 10 or 11, with IIS and SQL Server. For Azure, use the **Deploy to Azure** button in the [README](../README.md#deploy-to-azure), which sets up everything on this page for you. To try it on your own computer, see [Run it locally](../README.md#run-it-locally).

If you already run ADefHelpDesk, read [Upgrading](Upgrading.md) first.

## What you need

- SQL Server, on the same computer or another one.
- [IIS](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/) and the .NET 11 **Hosting Bundle** from the [.NET download page](https://dotnet.microsoft.com/download/dotnet/11.0). Install IIS first. If the bundle was there first, run its installer again.
- The [.NET 11 SDK](https://dotnet.microsoft.com/download) on the computer where you build the site. The server doesn't need it.
- [Log storage](Configuration.md#log-storage): an Azure Storage account, or Azurite.

## 1. Create the database

1. In SQL Server Management Studio, create an empty database.
2. Create a login for the site and give it the **db_owner** role in that database. The wizard needs it to create the tables.

## 2. Build the site

From the root of the repository:

```powershell
dotnet publish ADefHelpDeskWebApp/ADefHelpDeskWebApp.csproj -c Release -o C:\ADefHelpDesk
```

Copy the folder to the server if you built it somewhere else.

## 3. Set the connection strings

Open `appsettings.json` in the published folder and add a `ConnectionStrings` section, with your own values:

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Data Source=YOUR-SERVER;Initial Catalog=ADefHelpDesk;User ID=YOUR-LOGIN;Password=YOUR-PASSWORD;Encrypt=True"
  }
}
```

Keep the settings that are already in the file. If SQL Server uses a certificate that the web server doesn't trust, install a trusted one, or add `TrustServerCertificate=True` when both are on a network you control.

You can also use an environment variable called `ConnectionStrings__DefaultConnection`. It wins over the file, and an update can't overwrite it.

## 4. Create the IIS site

1. In IIS Manager, add an application pool with **.NET CLR version** set to **No Managed Code**.
2. In its **Advanced Settings**, set **Start Mode** to **AlwaysRunning** and **Idle Time-out** to **0**. Emails and logs are handled in the background, so the site should not go to sleep.
3. Add a website that uses this pool, with the published folder as its physical path.
4. Add an **https** binding with a certificate. The site sends plain HTTP to HTTPS.
5. Give the application pool's account (`IIS AppPool\<pool name>`) **Modify** permission on `App_Data` and `SystemFiles` in the published folder. Create `App_Data` if it isn't there. Uploaded files and changed email texts are saved in them.

## 5. Run the wizard

Open the site **right away**. The wizard asks for the log storage, creates the tables and then your administrator account. The [administrator guide](../ADefHelpDeskWebApp/wwwroot/help/administrator-guide.md#install) shows each step.

If the wizard says **The database is not available**, check the connection string and that the login can open the database. Its text mentions `aspire start`, which is only for running the site locally. Restart the application pool after you change the settings.

## Updating later

Back up the database and the published folder. Stop the application pool, publish the new version over the folder, and start the pool. Keep your own `appsettings.json`, `App_Data` and any files you changed in `SystemFiles`. Then open the site and sign in as a Super Administrator, in case the new version has database changes.
