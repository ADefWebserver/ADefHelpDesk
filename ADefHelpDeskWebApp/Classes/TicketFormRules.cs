using ADefHelpDeskWebApp.NextGen;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>The small decisions the ticket pages make, kept here so that they can be tested.</summary>
    public static class TicketFormRules
    {
        /// <summary>The text of the first comment of a new ticket: the Detail box, or the Description when Detail is empty.</summary>
        public static string FirstComment(string detail, string description) =>
            string.IsNullOrWhiteSpace(detail) ? description : detail;

        /// <summary>Whether the "Visible to requester" box starts ticked.</summary>
        public static bool IsVisibleToRequester(string detailType) => detailType == DetailTypes.Visible;

        /// <summary>Only comments can be shown or hidden. Work, and the messages between staff and the AI, never can.</summary>
        public static bool CanChangeVisibility(string detailType) =>
            detailType != DetailTypes.Work && detailType != DetailTypes.AiStaff;

        public static string DetailTypeToSave(string detailType, bool visibleToRequester) =>
            !CanChangeVisibility(detailType) ? detailType
            : visibleToRequester ? DetailTypes.Visible : DetailTypes.Hidden;

        /// <summary>The grid says how many rows to skip; the user search takes a page number that starts at 0.</summary>
        public static int ZeroBasedPage(int skip, int rowsPerPage) => rowsPerPage > 0 ? skip / rowsPerPage : 0;
    }
}
