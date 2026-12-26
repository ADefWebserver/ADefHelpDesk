#nullable enable
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Linq;

namespace ADefHelpDeskWebApp.Logging
{
    /// <summary>
    /// Host configuration first (ConnectionStrings:LogTables), then the
    /// LogStorageConnection row in the settings table.
    /// </summary>
    public sealed class LogStorageSettings : ILogStorageSettings
    {
        public const string SettingName = "LogStorageConnection";
        private readonly IConfiguration _config;
        private readonly object _gate = new();
        private string? _cached;
        private DateTime _cachedAtUtc = DateTime.MinValue;

        public LogStorageSettings(IConfiguration config)
        {
            _config = config;
        }

        public bool FromConfiguration => !string.IsNullOrWhiteSpace(_config.GetConnectionString("LogTables"));

        public string TablePrefix
        {
            get
            {
                string prefix = new string((_config["LogTablePrefix"] ?? "").Where(char.IsLetterOrDigit).ToArray());
                // A table name must start with a letter
                return prefix.Length == 0 || !char.IsLetter(prefix[0]) ? "ADefHelpDesk" : prefix;
            }
        }

        public string? ConnectionString
        {
            get
            {
                string? fromConfig = _config.GetConnectionString("LogTables");
                if (!string.IsNullOrWhiteSpace(fromConfig))
                {
                    return fromConfig;
                }

                lock (_gate)
                {
                    // A found value is kept for a minute, a missing one for 5 seconds,
                    // so that the wizard's save is picked up quickly on every server
                    double age = (DateTime.UtcNow - _cachedAtUtc).TotalSeconds;
                    if ((_cached != null && age < 60) || (_cached == null && age < 5))
                    {
                        return _cached;
                    }

                    _cached = ReadFromDatabase();
                    _cachedAtUtc = DateTime.UtcNow;
                    return _cached;
                }
            }
        }

        public void Refresh()
        {
            lock (_gate)
            {
                _cachedAtUtc = DateTime.MinValue;
                _cached = null;
            }
        }

        private string? ReadFromDatabase()
        {
            try
            {
                string? connection = _config.GetConnectionString("DefaultConnection");
                if (string.IsNullOrWhiteSpace(connection))
                {
                    return null;
                }

                using var conn = new SqlConnection(connection);
                conn.Open();
                using var cmd = new SqlCommand(
                    "IF OBJECT_ID('ADefHelpDesk_Settings') IS NOT NULL SELECT TOP 1 SettingValue FROM ADefHelpDesk_Settings WHERE SettingName = @name", conn);
                cmd.Parameters.AddWithValue("@name", SettingName);
                string? value = cmd.ExecuteScalar() as string;
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
