#nullable enable
using System;

namespace ADefHelpDeskWebApp.NextGen.ScreenHelp
{
    /// <summary>Where the customer is connecting from. Read in _Host.cshtml, where the request is reliable.</summary>
    public sealed record ClientInfo(string IpAddress, string UserAgent);

    /// <summary>
    /// One per browser tab (Blazor circuit). While the customer has allowed screen help
    /// on the help desk itself, the chat lives in a docked panel in the site layout, so
    /// that moving to another page does not remove the chat in the middle of helping.
    /// </summary>
    public sealed class ScreenHelpState
    {
        public int? DockedTaskId { get; private set; }
        public ClientInfo Client { get; set; } = new("", "");

        public event Action? Changed;

        public void Dock(int taskId)
        {
            DockedTaskId = taskId;
            Changed?.Invoke();
        }

        public void Undock()
        {
            if (DockedTaskId != null)
            {
                DockedTaskId = null;
                Changed?.Invoke();
            }
        }
    }
}
