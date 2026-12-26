var builder = DistributedApplication.CreateBuilder(args);

// The generated sa password is kept in this project's user secrets. It is also stored in the
// data volume, so if the secret is lost the volume must be deleted and recreated.
var sql = builder.AddSqlServer("sql")
    .WithImageTag("2022-latest")
    .WithDataVolume("adefhelpdesk-sql-data")
    .WithLifetime(ContainerLifetime.Persistent);

var database = sql.AddDatabase("ADefHelpDesk");

// Logs live in Azure Table Storage. Locally that is Azurite, the storage emulator,
// with a data volume so that logs survive a restart.
var storage = builder.AddAzureStorage("storage")
    .RunAsEmulator(emulator => emulator
        .WithDataVolume("adefhelpdesk-storage-data")
        .WithLifetime(ContainerLifetime.Persistent));

var logTables = storage.AddTables("LogTables");

// The web app reads its connection strings from ConnectionStrings:DefaultConnection
// and ConnectionStrings:LogTables.
builder.AddDotnetProject("web", "../ADefHelpDeskWebApp/ADefHelpDeskWebApp.csproj")
    .WithReference(database, connectionName: "DefaultConnection")
    .WithReference(logTables, connectionName: "LogTables")
    .WaitFor(database)
    .WaitFor(logTables)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();
