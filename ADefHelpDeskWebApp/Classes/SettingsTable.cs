#nullable enable
using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// Plain SQL access to ADefHelpDesk_Settings: one row per setting. A missing row is
    /// simply "not set" (null), unlike GeneralSettings, where one missing row blanks everything.
    /// </summary>
    public static class SettingsTable
    {
        public static async Task<string?> GetAsync(string connection, string name, CancellationToken ct = default)
        {
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT TOP 1 SettingValue FROM ADefHelpDesk_Settings WHERE SettingName = @name", conn);
            cmd.Parameters.AddWithValue("@name", name);
            return await cmd.ExecuteScalarAsync(ct) as string;
        }

        public static async Task<Dictionary<string, string>> GetAllAsync(string connection, CancellationToken ct = default)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT SettingName, SettingValue FROM ADefHelpDesk_Settings", conn);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
            }
            return result;
        }

        /// <summary>Updates the row, or adds it when it is missing.</summary>
        public static async Task SetAsync(string connection, string name, string value, CancellationToken ct = default)
        {
            await using var conn = new SqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
UPDATE ADefHelpDesk_Settings SET SettingValue = @value WHERE SettingName = @name
IF @@ROWCOUNT = 0
    INSERT INTO ADefHelpDesk_Settings (PortalID, SettingName, SettingValue) VALUES (0, @name, @value)", conn);
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.Add("@value", System.Data.SqlDbType.NVarChar, -1).Value = value ?? "";
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
