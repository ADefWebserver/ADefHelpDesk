using System;
using System.Linq;
using ADefHelpDeskWebApp.NextGen;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>
    /// The address used for links in emails. The address of the request comes from the visitor's
    /// Host header and can be false, so the site address set by the administrator wins.
    /// </summary>
    public static class SiteAddress
    {
        /// <summary>The configured site address, or <paramref name="requestAddress"/> while none is set. Always ends with "/".</summary>
        public static string ForLinks(string connection, string requestAddress)
        {
            string configured = null;

            try
            {
                var options = new DbContextOptionsBuilder<ADefHelpDeskContext>().UseSqlServer(connection).Options;
                using var context = new ADefHelpDeskContext(options);
                configured = context.AdefHelpDeskSettings.AsNoTracking()
                    .Where(x => x.SettingName == NextGenSettings.PublicBaseUrl)
                    .Select(x => x.SettingValue).FirstOrDefault()?.Trim();
            }
            catch (Exception)
            {
                // No database: there is no configured address either
            }

            string address = NextGenSettings.IsValidPublicBaseUrl(configured) ? configured : (requestAddress ?? "");
            return address.TrimEnd('/') + "/";
        }
    }
}
