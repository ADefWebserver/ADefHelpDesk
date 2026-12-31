using ADefHelpDeskWebApp.Upgrade;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>Which part of the install and upgrade wizard the home page shows.</summary>
public class WizardRulesTests
{
    [Fact]
    public void No_database_shows_install() => Assert.Equal("INSTALL", WizardRules.Mode(false, "00.00.00", false, false));

    [Fact]
    public void Empty_database_runs_scripts() => Assert.Equal("RUNSCRIPTS", WizardRules.Mode(true, "00.00.00", false, false));

    [Theory]
    [InlineData("01.00.00")]
    [InlineData("05.90.00")]
    public void Interrupted_install_continues_with_scripts(string version) => Assert.Equal("RUNSCRIPTS", WizardRules.Mode(true, version, false, false));

    [Fact]
    public void Upgrade_with_admin_shows_upgrade() => Assert.Equal("UPGRADE", WizardRules.Mode(true, "05.00.00", true, true));

    [Fact]
    public void Finished_install_without_admin_asks_for_one() => Assert.Equal("CreateAdministrator", WizardRules.Mode(true, UpgradeGate.CodeVersion, false, false));

    [Fact]
    public void Old_database_with_users_but_no_admin_does_not_run_scripts() => Assert.Equal("CreateAdministrator", WizardRules.Mode(true, "05.00.00", true, false));

    [Fact]
    public void Finished_site_shows_no_wizard() => Assert.Equal("", WizardRules.Mode(true, UpgradeGate.CodeVersion, true, true));
}
