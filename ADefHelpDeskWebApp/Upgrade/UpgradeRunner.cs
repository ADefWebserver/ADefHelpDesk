#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Upgrade
{
    /// <summary>
    /// Installs and upgrades the database. Every method holds a SQL session lock,
    /// so two people (or two servers) cannot run an upgrade at the same time, and
    /// every method is safe to repeat.
    /// </summary>
    public sealed class UpgradeRunner
    {
        /// <summary>The script that adds everything. The logs are copied after it.</summary>
        public const string PrepareVersion = "05.90.00";
        /// <summary>The script that drops the SQL log tables.</summary>
        public const string FinalVersion = "06.00.00";
        private const string LockName = "ADefHelpDesk-Upgrade";

        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;
        private readonly ILogStore _store;
        private readonly ILogStorageSettings _storage;
        private readonly LogMigrator _migrator;
        private readonly UpgradeGate _gate;

        public UpgradeRunner(IConfiguration config, IWebHostEnvironment env, ILogStore store,
            ILogStorageSettings storage, LogMigrator migrator, UpgradeGate gate)
        {
            _config = config;
            _env = env;
            _store = store;
            _storage = storage;
            _migrator = migrator;
            _gate = gate;
        }

        private string Connection => _config.GetConnectionString("DefaultConnection")!;

        /// <summary>
        /// Runs the scripts up to 05.90.00, saves the storage connection, copies the logs
        /// and checks the copy. The SQL log tables are not touched.
        /// </summary>
        public async Task<UpgradeResult> PrepareAndCopyAsync(string? logStorageConnection, TimeZoneInfo zone,
            IProgress<UpgradeProgress>? progress, CancellationToken ct)
        {
            await using var upgradeLock = await TryLockAsync(ct);
            if (upgradeLock == null)
            {
                return new UpgradeResult(false, "Lock", "An upgrade is already running. Please wait for it to finish.");
            }

            // ---- Log storage must work before anything is changed
            string? candidate = _storage.FromConfiguration
                ? _storage.ConnectionString
                : (string.IsNullOrWhiteSpace(logStorageConnection) ? _storage.ConnectionString : logStorageConnection.Trim());

            if (string.IsNullOrWhiteSpace(candidate))
            {
                return new UpgradeResult(false, "Storage", "Log storage is required. Enter an Azure Storage connection string (Azurite, the free local emulator, also works).");
            }

            try
            {
                progress?.Report(new UpgradeProgress("Testing log storage", 0, 1));
                await new TableLogStore(new FixedLogStorageSettings(candidate, _storage.TablePrefix)).ProbeAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpgradeResult(false, "Storage", "Log storage could not be used: " + ex.GetBaseException().Message);
            }

            // ---- Scripts up to 05.90.00
            try
            {
                await RunScriptsAsync(PrepareVersion, progress, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpgradeResult(false, "Scripts", ex.GetBaseException().Message);
            }

            // ---- Save the connection (the settings column is long enough only now)
            if (!_storage.FromConfiguration)
            {
                await SettingsTable.SetAsync(Connection, LogStorageSettings.SettingName, candidate, ct);
                _storage.Refresh();
            }

            // ---- Attachments must not stay public
            if (await SecureAttachmentsAsync(ct) is { } notSecured)
            {
                return notSecured;
            }

            // ---- Copy and check the logs
            if (string.CompareOrdinal(UpgradeGate.DatabaseVersion(Connection), FinalVersion) < 0)
            {
                try
                {
                    var copied = await _migrator.CopyAsync(zone, progress, ct);

                    if (!copied.Complete)
                    {
                        return new UpgradeResult(false, "Check",
                            $"Not every log row was copied (ticket log {copied.TicketCopied} of {copied.TicketSource}, system log {copied.SystemCopied} of {copied.SystemSource}). Nothing was deleted. Run the upgrade again to continue.");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return new UpgradeResult(false, "Copy", "Copying the logs stopped: " + ex.GetBaseException().Message + " Nothing was deleted. Run the upgrade again to continue.");
                }
            }

            return new UpgradeResult(true, null, null);
        }

        /// <summary>True when the SQL log tables hold rows, so the administrator must confirm a backup.</summary>
        public async Task<bool> HasSqlLogRowsAsync(CancellationToken ct = default)
        {
            var check = await _migrator.CheckAsync(null, ct);
            return check.TicketSource + check.SystemSource > 0;
        }

        /// <summary>
        /// Runs 06.00.00, which drops the SQL log tables. Refuses unless the copy is
        /// complete and, when there were rows, the administrator confirmed a backup.
        /// </summary>
        public async Task<UpgradeResult> DropSqlLogsAsync(bool backupConfirmed, CancellationToken ct)
        {
            await using var upgradeLock = await TryLockAsync(ct);
            if (upgradeLock == null)
            {
                return new UpgradeResult(false, "Lock", "An upgrade is already running. Please wait for it to finish.");
            }

            string version = UpgradeGate.DatabaseVersion(Connection);

            if (string.CompareOrdinal(version, FinalVersion) >= 0)
            {
                _gate.Recheck();
                return new UpgradeResult(true, null, null);
            }

            if (version != PrepareVersion)
            {
                return new UpgradeResult(false, "Scripts", "The logs have not been copied yet. Run the first part of the upgrade.");
            }

            LogMigrationResult check;
            try
            {
                check = await _migrator.CheckAsync(null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpgradeResult(false, "Check", "The copied logs could not be checked: " + ex.GetBaseException().Message);
            }

            if (!check.Complete)
            {
                return new UpgradeResult(false, "Check", "Not every log row is in log storage yet. Nothing was deleted. Run the first part of the upgrade again.");
            }

            if (check.TicketSource + check.SystemSource > 0 && !backupConfirmed)
            {
                return new UpgradeResult(false, "Backup", "Please confirm that you have a backup of the database. The SQL log tables are deleted in this step and cannot be brought back.");
            }

            // The last script marks the upgrade as finished, so this is checked again right before it
            if (await SecureAttachmentsAsync(ct) is { } notSecured)
            {
                return notSecured;
            }

            try
            {
                await RunScriptsAsync(FinalVersion, null, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpgradeResult(false, "Scripts", ex.GetBaseException().Message);
            }

            _gate.Recheck();
            return new UpgradeResult(true, null, null);
        }

        // ---- Attachments ------------------------------------------------------

        /// <summary>Removes public access from the attachment container. Null when that worked, or there is none.</summary>
        private async Task<UpgradeResult?> SecureAttachmentsAsync(CancellationToken ct)
        {
            try
            {
                await FileUtility.MakeFilesContainerPrivateAsync(Connection, ct);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UpgradeResult(false, "Attachments",
                    $"The Azure Storage container that holds the attachments ({FileUtility.FilesContainerName}) could not be made private, so files in it may be readable by anyone. " +
                    "Check that the storage account can be reached and that its key is still valid (setting AzureStorageConnection in the table ADefHelpDesk_Settings). If attachments are no longer kept there, change the setting StorageFileType to FileSystem. Then run the upgrade again. " +
                    "Nothing was deleted. Error: " + ex.GetBaseException().Message);
            }
        }

        // ---- Scripts ----------------------------------------------------------

        /// <summary>Every script in the SQLScripts folder, lowest version first. The file name is the version.</summary>
        public IReadOnlyList<(string Version, string Path)> Scripts()
        {
            string folder = Path.Combine(_env.ContentRootPath, "SQLScripts");

            return Directory.GetFiles(folder)
                .Where(x => x.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                .Select(x => (Version: Path.GetFileNameWithoutExtension(x), Path: x))
                .Where(x => x.Version.Length == 8 && x.Version.All(c => char.IsDigit(c) || c == '.'))
                .OrderBy(x => x.Version, StringComparer.Ordinal)
                .ToList();
        }

        private async Task RunScriptsAsync(string upToVersion, IProgress<UpgradeProgress>? progress, CancellationToken ct)
        {
            string current = UpgradeGate.DatabaseVersion(Connection);
            var toRun = Scripts()
                .Where(x => string.CompareOrdinal(x.Version, current) > 0 && string.CompareOrdinal(x.Version, upToVersion) <= 0)
                .ToList();

            int done = 0;
            foreach (var script in toRun)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new UpgradeProgress("Running script " + script.Version, done, toRun.Count));

                await using var conn = new SqlConnection(Connection);
                await conn.OpenAsync(ct);
                await using var cmd = new SqlCommand(await File.ReadAllTextAsync(script.Path, ct), conn) { CommandTimeout = 600 };

                try
                {
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                catch (SqlException ex)
                {
                    throw new InvalidOperationException($"Script {script.Version} failed: {ex.Message}", ex);
                }

                done++;
            }

            progress?.Report(new UpgradeProgress("Scripts finished", toRun.Count, toRun.Count));
        }

        // ---- Lock -------------------------------------------------------------

        /// <summary>A SQL session lock, held while the returned connection is open. Null when someone else holds it.</summary>
        private async Task<SqlConnection?> TryLockAsync(CancellationToken ct)
        {
            var conn = new SqlConnection(Connection);
            try
            {
                await conn.OpenAsync(ct);
                await using var cmd = new SqlCommand(
                    "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r", conn);
                cmd.Parameters.AddWithValue("@name", LockName);
                int result = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));

                if (result >= 0)
                {
                    return conn;
                }
            }
            catch (Exception)
            {
                await conn.DisposeAsync();
                throw;
            }

            await conn.DisposeAsync();
            return null;
        }
    }

    /// <summary>A fixed connection, used to test a connection string before it is saved.</summary>
    public sealed class FixedLogStorageSettings : ILogStorageSettings
    {
        public FixedLogStorageSettings(string? connectionString, string tablePrefix)
        {
            ConnectionString = connectionString;
            TablePrefix = tablePrefix;
        }

        public string? ConnectionString { get; set; }
        public bool FromConfiguration => false;
        public string TablePrefix { get; }
        public void Refresh() { }
    }
}
