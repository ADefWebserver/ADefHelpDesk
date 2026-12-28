using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Staff;

namespace ADefHelpDeskWebApp.Tests;

public class TicketFormRulesTests
{
    [Theory]
    [InlineData("The detail", "The title", "The detail")]
    [InlineData("", "The title", "The title")]
    [InlineData("  ", "The title", "The title")]
    [InlineData(null, "The title", "The title")]
    public void The_first_comment_is_the_detail(string? detail, string description, string expected) =>
        Assert.Equal(expected, TicketFormRules.FirstComment(detail, description));

    [Theory]
    [InlineData(DetailTypes.Visible, true)]
    [InlineData(DetailTypes.Hidden, false)]
    [InlineData(DetailTypes.Work, false)]
    [InlineData(DetailTypes.AiStaff, false)]
    public void Saving_an_edit_without_touching_the_box_keeps_the_type(string detailType, bool visible)
    {
        Assert.Equal(visible, TicketFormRules.IsVisibleToRequester(detailType));
        Assert.Equal(detailType, TicketFormRules.DetailTypeToSave(detailType, TicketFormRules.IsVisibleToRequester(detailType)));
    }

    [Theory]
    [InlineData(DetailTypes.Hidden, true, DetailTypes.Visible)]
    [InlineData(DetailTypes.Visible, false, DetailTypes.Hidden)]
    [InlineData(DetailTypes.Work, true, DetailTypes.Work)]
    [InlineData(DetailTypes.AiStaff, true, DetailTypes.AiStaff)]
    public void The_box_changes_comments_only(string detailType, bool ticked, string expected) =>
        Assert.Equal(expected, TicketFormRules.DetailTypeToSave(detailType, ticked));

    [Theory]
    [InlineData(0, 10, 0)]
    [InlineData(10, 10, 1)]
    [InlineData(40, 20, 2)]
    [InlineData(0, 0, 0)]
    public void Rows_to_skip_become_a_page_number(int skip, int top, int page) =>
        Assert.Equal(page, TicketFormRules.ZeroBasedPage(skip, top));

    [Fact]
    public void A_refused_change_says_what_happened()
    {
        var open = new DraftView(1, 1, "", "", SendAs.Ai, DraftState.Draft, []);
        Assert.Contains("latest version", StaffAssistService.ConflictText(open));
        Assert.Contains("already sent or discarded", StaffAssistService.ConflictText(open with { State = DraftState.Approved }));
        Assert.Contains("already sent or discarded", StaffAssistService.ConflictText(open with { State = DraftState.Discarded }));
        Assert.Contains("already sent or discarded", StaffAssistService.ConflictText(null));
    }
}
