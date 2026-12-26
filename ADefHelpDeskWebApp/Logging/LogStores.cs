#nullable enable
namespace ADefHelpDeskWebApp.Logging
{
    /// <summary>
    /// The log store for the static methods that cannot take a service. Set once at start-up.
    /// </summary>
    public static class LogStores
    {
        public static ILogStore? Current { get; set; }
    }
}
