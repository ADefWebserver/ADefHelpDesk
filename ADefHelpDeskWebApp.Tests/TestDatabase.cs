using AdefHelpDeskBase.Models.DataContext;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Testcontainers.Azurite;
using Testcontainers.MsSql;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>One SQL Server container for the whole test run. Needs Docker.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder()
        .WithImage("mcr.microsoft.com/mssql/server:2022-latest")
        .Build();

    public string MasterConnection => _container.GetConnectionString();

    private readonly AzuriteContainer _azurite = new AzuriteBuilder()
        .WithImage("mcr.microsoft.com/azure-storage/azurite:latest")
        .WithCommand("--skipApiVersionCheck")
        .Build();

    /// <summary>Connection string of the Azurite storage emulator.</summary>
    public string StorageConnection => _azurite.GetConnectionString();

    public Task InitializeAsync()
    {
        // The test host runs as Development: the local test accounts must not be created in test databases
        Environment.SetEnvironmentVariable("DevTestAccounts__Enabled", "false");
        return Task.WhenAll(_container.StartAsync(), _azurite.StartAsync());
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
        await _azurite.DisposeAsync();
    }

    /// <summary>Creates a new empty database and returns its connection string.</summary>
    public async Task<string> CreateEmptyDatabaseAsync()
    {
        string name = "Test_" + Guid.NewGuid().ToString("N");

        await using (var conn = new SqlConnection(MasterConnection))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"CREATE DATABASE [{name}]", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        return new SqlConnectionStringBuilder(MasterConnection) { InitialCatalog = name }.ConnectionString;
    }

    /// <summary>Creates a database and runs the install scripts up to and including the given version.</summary>
    public async Task<string> CreateDatabaseAsync(string upToVersion = TestPaths.CurrentVersion)
    {
        string connection = await CreateEmptyDatabaseAsync();

        foreach (var script in TestPaths.Scripts())
        {
            if (string.CompareOrdinal(Path.GetFileNameWithoutExtension(script), upToVersion) > 0)
            {
                break;
            }

            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(await File.ReadAllTextAsync(script), conn) { CommandTimeout = 120 };
            await cmd.ExecuteNonQueryAsync();
        }

        return connection;
    }

    public static ADefHelpDeskContext Context(string connection)
    {
        var options = new DbContextOptionsBuilder<ADefHelpDeskContext>().UseSqlServer(connection).Options;
        return new ADefHelpDeskContext(options);
    }
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlServerFixture> { }

public static class TestPaths
{
    /// <summary>The newest version the scripts produce. Change when a script is added.</summary>
    public const string CurrentVersion = "06.00.00";

    /// <summary>The web project's content folder as copied to the test output.</summary>
    public static string ContentRoot => AppContext.BaseDirectory;

    public static string SystemFiles => Path.Combine(ContentRoot, "SystemFiles");

    public static IEnumerable<string> Scripts() =>
        Directory.GetFiles(Path.Combine(ContentRoot, "SQLScripts"))
            .OrderBy(x => Path.GetFileName(x), StringComparer.OrdinalIgnoreCase);
}
