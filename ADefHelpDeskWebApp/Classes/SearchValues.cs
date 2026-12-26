using System;
using System.Collections.Generic;
using System.Globalization;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// Allow-lists for the values that spSearchTasks places into the SQL it builds.
    /// An unknown value is ignored (treated as "no filter"), never passed through.
    /// </summary>
    public static class SearchValues
    {
        public static readonly string[] Statuses = { "New", "Active", "On Hold", "Resolved", "Cancelled" };
        public static readonly string[] Priorities = { "Normal", "High", "Low" };

        private static readonly Dictionary<string, string> SortFields = new(StringComparer.OrdinalIgnoreCase)
        {
            ["taskId"] = "ADefHelpDesk_Tasks.TaskID",
            ["ADefHelpDesk_Tasks.TaskID"] = "ADefHelpDesk_Tasks.TaskID",
            ["status"] = "ADefHelpDesk_Tasks.Status",
            ["priority"] = "ADefHelpDesk_Tasks.Priority",
            ["dueDate"] = "ADefHelpDesk_Tasks.DueDate",
            ["createdDate"] = "ADefHelpDesk_Tasks.CreatedDate",
            ["description"] = "ADefHelpDesk_Tasks.Description",
            ["assignedRoleName"] = "ADefHelpDesk_Tasks.AssignedRoleID",
            ["assignedRoleId"] = "ADefHelpDesk_Tasks.AssignedRoleID",
            ["requesterName"] = "ADefHelpDesk_Tasks.RequesterName",
        };

        public static string Status(string value) => Pick(value, Statuses);

        public static string Priority(string value) => Pick(value, Priorities);

        public static string SortOrder(string value) =>
            string.Equals(value?.Trim(), "desc", StringComparison.OrdinalIgnoreCase) ? "desc" : "asc";

        public static string SortField(string value) =>
            value != null && SortFields.TryGetValue(value.Trim(), out var column) ? column : "";

        /// <summary>A date the procedure can convert with style 102 (yyyy.mm.dd), or empty.</summary>
        public static string Date(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            if (DateTime.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date)
                || DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            {
                return date.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
            }

            return "";
        }

        public static int RoleId(string value) =>
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;

        private static string Pick(string value, string[] allowed)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            foreach (var item in allowed)
            {
                if (string.Equals(item, value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return "";
        }
    }
}
