using ADefHelpDeskWebApp.NextGen.Ai;

namespace ADefHelpDeskWebApp.Tests;

public class PromptTests
{
    // The app only sends email. A customer who replies to one never reaches the ticket.
    [Fact]
    public void Drafts_send_the_customer_to_the_ticket_not_to_email()
    {
        string draft = Prompts.StaffAssist("AI Assistant", "Help Desk");
        Assert.Contains("Never ask the customer to reply to the email", draft);
        Assert.Contains("link to the ticket", draft);

        string suggestion = Prompts.CommentSuggestion("AI Assistant", "Help Desk");
        Assert.Contains("Never ask the customer to reply by email", suggestion);
        Assert.Contains("reply on the ticket", suggestion);
    }
}
