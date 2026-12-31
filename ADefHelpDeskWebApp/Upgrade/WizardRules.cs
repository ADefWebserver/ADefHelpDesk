#nullable enable
using System;

namespace ADefHelpDeskWebApp.Upgrade
{
    /// <summary>Decides which part of the install and upgrade wizard the home page shows.</summary>
    internal static class WizardRules
    {
        /// <summary>INSTALL (no database), RUNSCRIPTS, CreateAdministrator, UPGRADE, or empty when the site is ready.</summary>
        /// <param name="version">The highest version in the database, "00.00.00" when it has none.</param>
        internal static string Mode(bool canConnect, string version, bool hasUsers, bool hasAdmin)
        {
            if (!canConnect)
            {
                return "INSTALL";
            }

            bool behind = string.CompareOrdinal(version, UpgradeGate.CodeVersion) < 0;

            // Without any user, an older version is a first install that stopped halfway, not an old
            // site: go on with the scripts. Asking for an administrator would fail on missing tables.
            if (version == "00.00.00" || (behind && !hasUsers))
            {
                return "RUNSCRIPTS";
            }

            if (!hasAdmin)
            {
                return "CreateAdministrator";
            }

            return behind ? "UPGRADE" : "";
        }
    }
}
