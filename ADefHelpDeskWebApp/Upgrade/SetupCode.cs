#nullable enable
using System.Security.Cryptography;
using System.Text;

namespace ADefHelpDeskWebApp.Upgrade
{
    /// <summary>The optional Setup:Code. When it is set, only someone who knows it can create the first administrator.</summary>
    internal static class SetupCode
    {
        /// <summary>True when a code is set. A code of only spaces counts as set: it must not leave the site open.</summary>
        internal static bool Needed(string? configured) => !string.IsNullOrEmpty(configured);

        /// <summary>False when a code is set that nobody can enter, because it has only spaces.</summary>
        internal static bool Usable(string? configured) => !string.IsNullOrWhiteSpace(configured);

        /// <summary>Compares without the spaces around both codes. A code of only spaces never matches.</summary>
        internal static bool Matches(string? configured, string? entered) =>
            Usable(configured) && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes((entered ?? "").Trim()),
                Encoding.UTF8.GetBytes(configured!.Trim()));
    }
}
