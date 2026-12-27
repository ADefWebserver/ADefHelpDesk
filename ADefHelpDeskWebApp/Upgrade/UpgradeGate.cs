#nullable enable
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;

namespace ADefHelpDeskWebApp.Upgrade
{
    /// <summary>
    /// Compares the database version with the version this code needs. Until they
    /// match, only the install and upgrade wizard and sign-in may be used: pages show
    /// "upgrade in progress", APIs return 503 and background workers wait.
    /// </summary>
    public sealed class UpgradeGate
    {
        /// <summary>The database version this code needs. Change it when a script is added.</summary>
        public const string CodeVersion = "06.00.00";

        private readonly IConfiguration _config;
        private readonly object _gate = new();
        private bool _ready;
        private DateTime _checkedUtc = DateTime.MinValue;

        public UpgradeGate(IConfiguration config)
        {
            _config = config;
        }

        /// <summary>True once the database is at the code's version. Checked at most every 3 seconds until then.</summary>
        public bool IsReady
        {
            get
            {
                if (_ready)
                {
                    return true;
                }

                lock (_gate)
                {
                    if (!_ready && (DateTime.UtcNow - _checkedUtc).TotalSeconds >= 3)
                    {
                        _checkedUtc = DateTime.UtcNow;

                        try
                        {
                            _ready = string.CompareOrdinal(DatabaseVersion(_config.GetConnectionString("DefaultConnection")), CodeVersion) >= 0;
                        }
                        catch (SqlException)
                        {
                            // The database cannot be read: not ready. Checked again in 3 seconds.
                            _ready = false;
                        }
                    }

                    return _ready;
                }
            }
        }

        /// <summary>Check again on the next call, after the wizard finished a step.</summary>
        public void Recheck()
        {
            lock (_gate)
            {
                _ready = false;
                _checkedUtc = DateTime.MinValue;
            }
        }

        /// <summary>The highest version in the database, "00.00.00" when it has none. A database error goes to the caller: it does not mean "not installed".</summary>
        public static string DatabaseVersion(string? connection)
        {
            if (string.IsNullOrWhiteSpace(connection))
            {
                return "00.00.00";
            }

            using var conn = new SqlConnection(connection);
            conn.Open();
            using var cmd = new SqlCommand(
                "IF OBJECT_ID('ADefHelpDesk_Version') IS NOT NULL SELECT MAX(VersionNumber) FROM ADefHelpDesk_Version", conn);
            string? version = cmd.ExecuteScalar() as string;
            return string.IsNullOrWhiteSpace(version) ? "00.00.00" : version.Trim();
        }
    }
}
