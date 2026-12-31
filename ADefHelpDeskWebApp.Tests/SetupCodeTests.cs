using ADefHelpDeskWebApp.Upgrade;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>Who may create the first administrator.</summary>
public class SetupCodeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_code_is_not_asked_for(string? configured) => Assert.False(SetupCode.Needed(configured));

    [Theory]
    [InlineData("            ")]
    [InlineData("\t")]
    public void Only_spaces_closes_the_site(string configured)
    {
        Assert.True(SetupCode.Needed(configured));
        Assert.False(SetupCode.Usable(configured));
        Assert.False(SetupCode.Matches(configured, configured));
        Assert.False(SetupCode.Matches(configured, ""));
        Assert.False(SetupCode.Matches(configured, null));
    }

    [Fact]
    public void Right_code_matches_without_the_spaces_around_it() => Assert.True(SetupCode.Matches(" goodcode-1234 ", "goodcode-1234 "));

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    [InlineData(null)]
    public void Wrong_code_does_not_match(string? entered) => Assert.False(SetupCode.Matches("goodcode-1234", entered));
}
