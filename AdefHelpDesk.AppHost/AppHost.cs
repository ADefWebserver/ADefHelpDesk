var builder = DistributedApplication.CreateBuilder(args);

// The generated sa password is kept in this project's user secrets. It is also stored in the
// data volume, so if the secret is lost the volume must be deleted and recreated.
var sql = builder.AddSqlServer("sql")
    .WithImageTag("2022-latest")
    .WithDataVolume("adefhelpdesk-sql-data")
    .WithLifetime(ContainerLifetime.Persistent);

var database = sql.AddDatabase("ADefHelpDesk");

// The web app reads its connection string from ConnectionStrings:DefaultConnection.
builder.AddDotnetProject("web", "../ADefHelpDeskWebApp/ADefHelpDeskWebApp.csproj")
    .WithReference(database, connectionName: "DefaultConnection")
    .WaitFor(database)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();
