using System.Linq;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// Sign-in failures and changes to accounts, written to the system log. Passwords, codes
    /// and tokens are never passed to it. Line breaks are removed, so that a name typed by a
    /// visitor cannot look like a second log entry.
    /// </summary>
    public static class SecurityLog
    {
        public const string LoginFailed = "LoginFailed";
        public const string LoginLockedOut = "LoginLockedOut";
        public const string ApiLoginFailed = "ApiLoginFailed";
        public const string UserCreated = "UserCreated";
        public const string UserChanged = "UserChanged";
        public const string UserDeleted = "UserDeleted";
        public const string PasswordChanged = "PasswordChanged";

        public static void Write(string connection, string type, string userName, string message) =>
            Log.InsertSystemLog(connection, type, Clean(userName, 256), Clean(message, 1000));

        /// <summary>One line of at most <paramref name="max"/> characters.</summary>
        public static string Clean(string value, int max)
        {
            string line = new string((value ?? "").Select(c => char.IsControl(c) || c == '\u2028' || c == '\u2029' ? ' ' : c).ToArray());
            return line.Length > max ? line.Substring(0, max) : line;
        }
    }
}
