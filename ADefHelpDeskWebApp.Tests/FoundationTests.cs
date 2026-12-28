using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;

namespace ADefHelpDeskWebApp.Tests;

[Collection("sql")]
public class FoundationTests(SqlServerFixture sql)
{
    private async Task<NextGenHarness> NewAsync() =>
        await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync();

    [Fact]
    public async Task Missing_setting_gives_its_default()
    {
        var h = await NewAsync();
        await h.Settings.SetAsync(NextGenSettings.IdleCloseHours, "48");
        Assert.Equal(48, (await h.Settings.GetAsync()).IdleCloseHours);

        // Rows are missing or hold nonsense: each gives its default, the others are untouched
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync(
            "DELETE FROM ADefHelpDesk_Settings WHERE SettingName IN ('NextGen:IdleCloseHours', 'NextGen:AiName', 'NextGen:AnswerNewTickets')"));
        await h.Settings.SetAsync(NextGenSettings.DailyTurnsPerCustomer, "not a number");
        await h.Settings.SetAsync(NextGenSettings.SuggestOnComments, "Sometimes");

        var options = await h.Settings.GetAsync();
        Assert.Equal(24, options.IdleCloseHours);
        Assert.Equal("AI Assistant", options.AiName);
        Assert.True(options.AnswerNewTickets);
        Assert.Equal(40, options.DailyTurnsPerCustomer);
        Assert.Equal(SuggestMode.Off, options.SuggestOnComments);
        Assert.True(options.Enabled);
        Assert.Equal("https://helpdesk.example.test", options.PublicBaseUrl);

        // The old settings class still works with the new rows present
        Assert.Equal("ADefHelpDesk", new GeneralSettings(h.Db).ApplicationName);

        // Host configuration overrides the stored key
        var withKey = new NextGenSettings(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = h.Db, ["Ai:ApiKey"] = "from-config",
        }).Build());
        Assert.Equal("from-config", (await withKey.GetAsync()).Ai.ApiKey);
        Assert.True((await withKey.GetAsync()).AiKeyFromConfiguration);
    }

    [Fact]
    public async Task Signed_in_user_without_a_help_desk_record_gets_no_actor()
    {
        var h = await NewAsync();

        ClaimsPrincipal Principal(string? name) =>
            new(new ClaimsIdentity(name == null ? Array.Empty<Claim>() : new[] { new Claim(ClaimTypes.Name, name) }, name == null ? null : "test"));

        Assert.Null(await h.Actors.FromPrincipalAsync(Principal("someone-who-is-not-in-the-help-desk")));
        Assert.Null(await h.Actors.FromPrincipalAsync(Principal(null)));
        Assert.Null(await h.Actors.FromPrincipalAsync(null));
        Assert.Null(await h.Actors.FromUserIdAsync(0, ActorChannel.Mcp));
        Assert.Null(await h.Actors.FromUserIdAsync(-1, ActorChannel.Mcp));

        var staff = await h.Actors.FromPrincipalAsync(Principal(h.StaffUser.Username));
        Assert.NotNull(staff);
        Assert.True(staff!.IsStaff);
        Assert.False(staff.IsSuperUser);
        Assert.Equal(new[] { h.CatchAllRoleId, h.BillingRoleId }.OrderBy(x => x), staff.RoleIds.OrderBy(x => x));

        var customer = await h.Actors.FromPrincipalAsync(Principal(h.Customer.Username));
        Assert.False(customer!.IsStaff);
    }

    [Fact]
    public async Task Mode_cannot_be_turned_on_with_a_failing_item()
    {
        var h = await NewAsync();
        var readiness = new NextGenReadiness(h.Settings, h.Factory, h.TableStore, h.Config);

        // Nothing tested, no SMTP
        var items = await readiness.CheckAsync();
        Assert.False(items.Single(x => x.Key == "Ai").Ok);
        Assert.False(items.Single(x => x.Key == "Email").Ok);
        Assert.True(items.Single(x => x.Key == "CatchAll").Ok);
        Assert.True(items.Single(x => x.Key == "SiteAddress").Ok);
        Assert.True(items.Single(x => x.Key == "LogStorage").Ok);

        // The test passes (the fake calls the tool and repeats its result), and is remembered by fingerprint
        h.Ai.OnOther = messages => FakeChatClient.ToolResults(messages) == 0
            ? FakeChatClient.Call("get_test_code")
            : FakeChatClient.Text("The code is " + messages.SelectMany(x => x.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().Last().Result);

        var options = (await h.Settings.GetAsync()).Ai;
        var test = await h.Clients.TestAsync(options);
        Assert.True(test.Ok, test.Message);
        await h.Settings.SetAsync(NextGenSettings.AiTestedFingerprint, options.Fingerprint());

        var general = new GeneralSettings(h.Db);
        general.UpdateSMTPServer(h.Db, "smtp.example.test");
        general.UpdateSMTPFromEmail(h.Db, "help@example.test");

        Assert.All(await readiness.CheckAsync(), x => Assert.True(x.Ok, x.Message));

        // A change to the connection invalidates the test
        await h.Settings.SetAsync(NextGenSettings.AiModel, "another-model");
        Assert.False((await readiness.CheckAsync()).Single(x => x.Key == "Ai").Ok);

        // A model that does not call the tool fails the test
        h.Ai.OnOther = _ => FakeChatClient.Text("Hello");
        Assert.False((await h.Clients.TestAsync(options)).Ok);
        Assert.False((await h.Clients.TestAsync(options with { ApiKey = "" })).Ok);

        // No member in the catch-all role, a bad site address, dead log storage
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("DELETE FROM ADefHelpDesk_UserRoles WHERE RoleID = {0}", h.CatchAllRoleId));
        await h.Settings.SetAsync(NextGenSettings.PublicBaseUrl, "http://helpdesk.example.test");
        h.Storage.ConnectionString = TestHost.DeadStorage;
        items = await readiness.CheckAsync();
        Assert.False(items.Single(x => x.Key == "CatchAll").Ok);
        Assert.False(items.Single(x => x.Key == "SiteAddress").Ok);
        Assert.False(items.Single(x => x.Key == "LogStorage").Ok);
        Assert.True(NextGenSettings.IsValidPublicBaseUrl("http://localhost:5000"));
    }

    [Fact]
    public async Task Catch_all_rules()
    {
        var h = await NewAsync();
        var admin = await h.Actor(h.Admin);

        // A second catch-all is refused
        var second = await h.Roles.SaveAsync(admin, h.BillingRoleId, "Billing", true, false, false, (await h.Roles.GetAllAsync()).Single(x => x.RoleId == h.BillingRoleId).RowVer);
        Assert.False(second.Ok);
        Assert.Contains("already the catch-all", second.Message);
        Assert.Single(await h.Roles.GetAllAsync(), x => x.IsCatchAll);

        // The catch-all cannot be deleted; another role can
        var refused = RoleController.DeleteRole(h.CatchAllRoleId, h.Db);
        Assert.False(refused.Success);
        Assert.Contains("catch-all", refused.StatusMessage);
        Assert.Equal(1, await h.QueryAsync(c => c.AdefHelpDeskRoles.CountAsync(x => x.Id == h.CatchAllRoleId)));

        // Role members without superuser cannot change roles
        var staff = await h.Actor(h.StaffUser);
        Assert.False((await h.Roles.SaveAsync(staff, h.BillingRoleId, "Mine now", false, false, true, null)).Ok);
        var controller = new RoleController(h.Config);
        Assert.False(controller.Put(h.BillingRoleId, new RoleDTO { iD = h.BillingRoleId, roleName = "Hacked" }, h.StaffUser.Username).Success);
        Assert.Null(controller.Post(new RoleDTO { roleName = "New" }, h.StaffUser.Username));
        Assert.False(controller.Delete(h.BillingRoleId, h.StaffUser.Username).Success);
        Assert.True(controller.Put(h.BillingRoleId, new RoleDTO { iD = h.BillingRoleId, roleName = "Billing team" }, h.Admin.Username).Success);

        // An API client updating a role does not blank its description
        Assert.Equal("Invoices, refunds and payments.", (await h.Roles.GetAllAsync()).Single(x => x.RoleId == h.BillingRoleId).TicketDescription);

        // Descriptions saved together: all or nothing
        var roles = await h.Roles.GetAllAsync();
        var versions = roles.ToDictionary(x => x.RoleId, x => x.RowVer);
        Assert.True((await h.Roles.SaveAsync(admin, h.BillingRoleId, "Changed by someone else", false, false, false, versions[h.BillingRoleId])).Ok);
        var stale = await h.Roles.SaveDescriptionsAsync(admin, new Dictionary<int, string> { [h.CatchAllRoleId] = "A", [h.BillingRoleId] = "B" }, versions);
        Assert.False(stale.Ok);
        Assert.True(stale.Conflict);
        Assert.Equal("Everything else.", (await h.Roles.GetAllAsync()).Single(x => x.RoleId == h.CatchAllRoleId).TicketDescription);

        roles = await h.Roles.GetAllAsync();
        Assert.True((await h.Roles.SaveDescriptionsAsync(admin, new Dictionary<int, string> { [h.CatchAllRoleId] = "A", [h.BillingRoleId] = "B" }, roles.ToDictionary(x => x.RoleId, x => x.RowVer))).Ok);
        Assert.Equal("B", (await h.Roles.GetAllAsync()).Single(x => x.RoleId == h.BillingRoleId).TicketDescription);

        // Deleting a role removes its description row with it
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("DELETE FROM ADefHelpDesk_UserRoles WHERE RoleID = {0}", h.BillingRoleId));
        Assert.True(RoleController.DeleteRole(h.BillingRoleId, h.Db).Success);
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskAiRole.CountAsync(x => x.RoleId == h.BillingRoleId)));
    }

    [Fact]
    public async Task User_with_token_can_be_deleted()
    {
        var h = await NewAsync();

        await h.QueryAsync(async c =>
        {
            c.AdefHelpDeskMcpToken.Add(new AdefHelpDeskMcpToken
            {
                UserId = h.StaffUser.UserId, Name = "laptop", Scope = "admin", TokenHash = new byte[32], Prefix = "adhd_abc", ExpiresUtc = DateTime.UtcNow.AddDays(90),
            });
            return await c.SaveChangesAsync();
        });

        // The same steps the user manager takes: the roles and the user, in one save
        await h.QueryAsync(async c =>
        {
            var user = await c.AdefHelpDeskUsers.Include(x => x.AdefHelpDeskUserRoles).SingleAsync(x => x.UserId == h.StaffUser.UserId);
            c.AdefHelpDeskUserRoles.RemoveRange(user.AdefHelpDeskUserRoles);
            c.AdefHelpDeskUsers.Remove(user);
            return await c.SaveChangesAsync();
        });

        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskUsers.CountAsync(x => x.UserId == h.StaffUser.UserId)));
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskUserRoles.CountAsync(x => x.UserId == h.StaffUser.UserId)));
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskMcpToken.CountAsync()));
    }

    [Fact]
    public async Task Knowledgebase_pages_history_and_search()
    {
        var h = await NewAsync();
        var approver = await h.Actor(h.StaffUser);   // member of a role with CanApproveKb
        var customer = await h.CustomerActor();

        // Create, link, edit
        var created = await h.Kb.SaveAsync(approver, new KbEdit(null, "/Sync//Reset-sync/", "Reset sync", "resync; restart sync", "sync", "Customer", null, null, "See also [[Sync/Calendar]] and [[Missing/Page|this]]."), null);
        Assert.True(created.Ok, created.Message);
        var page = await h.Kb.ReadAsync(KbReader.Staff, "sync/reset-sync");
        Assert.Equal("Sync/Reset-sync", page!.Path);

        Assert.Equal(KbSaveStatus.PathExists, (await h.Kb.SaveAsync(approver, new KbEdit(null, "Sync/Reset-sync", "Again", "", "", "Customer", null, null, "x"), null)).Status);
        Assert.Equal(KbSaveStatus.TooLarge, (await h.Kb.SaveAsync(approver, new KbEdit(null, "Big", "Big", "", "", "Customer", null, null, new string('x', 256 * 1024 + 1)), null)).Status);
        Assert.Equal(KbSaveStatus.Invalid, (await h.Kb.SaveAsync(approver, new KbEdit(null, "", "No path", "", "", "Customer", null, null, "x"), null)).Status);

        // Other staff and customers can only read
        var reader = TestData.AddUser(h.Db, "reader");
        await h.QueryAsync(async c => { c.AdefHelpDeskUserRoles.Add(new AdefHelpDeskUserRoles { UserId = reader.UserId, RoleId = h.BillingRoleId }); return await c.SaveChangesAsync(); });
        Assert.Equal(KbSaveStatus.NotAllowed, (await h.Kb.SaveAsync(await h.Actor(reader), new KbEdit(page.PageId, page.Path, "Changed", "", "", "Customer", null, null, "x"), page.RowVer)).Status);
        Assert.Equal(KbSaveStatus.NotAllowed, (await h.Kb.SaveAsync(customer, new KbEdit(null, "Mine", "Mine", "", "", "Customer", null, null, "x"), null)).Status);
        Assert.Equal(KbSaveStatus.NotAllowed, (await h.Kb.DeleteAsync(await h.Actor(reader), page.PageId, page.RowVer)).Status);

        // An edit keeps the old version; a stale edit is a conflict
        var edited = await h.Kb.SaveAsync(approver, new KbEdit(page.PageId, page.Path, "Reset sync (new)", page.Aliases, page.Tags, "Customer", null, null, "Second text."), page.RowVer);
        Assert.True(edited.Ok);
        Assert.Equal(KbSaveStatus.Conflict, (await h.Kb.SaveAsync(approver, new KbEdit(page.PageId, page.Path, "Stale", "", "", "Customer", null, null, "stale"), page.RowVer)).Status);

        var versions = await h.Kb.ListVersionsAsync(approver, page.PageId);
        Assert.Single(versions);
        Assert.Equal("Reset sync", versions[0].Title);

        // Restore saves the old version as a new one
        var restored = await h.Kb.RestoreAsync(approver, page.PageId, versions[0].VersionNumber, edited.RowVer!);
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal("Reset sync", (await h.Kb.ReadAsync(KbReader.Staff, page.Path))!.Title);
        Assert.Equal(2, (await h.Kb.ListVersionsAsync(approver, page.PageId)).Count);

        // Links: an existing page, and a missing one shown as "create this page"
        await h.AddPageAsync("Sync/Calendar", "Calendar", "Calendar text.");
        string html = MarkdownRenderer.KbToHtml((await h.Kb.ReadAsync(KbReader.Staff, page.Path))!.Markdown, (await h.Kb.ListAsync(KbReader.Staff)).Select(x => x.Path).ToList());
        Assert.Contains("knowledgebase?page=Sync%2FCalendar", html);
        Assert.Contains("this (create this page)", html);
        Assert.DoesNotContain("<script", MarkdownRenderer.ToHtml("Hi <script>alert(1)</script> **bold**"));
        Assert.Contains("<strong>bold</strong>", MarkdownRenderer.ToHtml("Hi <script>alert(1)</script> **bold**"));

        // Search: title beats body, punctuation splits words, common words are dropped
        await h.AddPageAsync("Billing/Invoices", "Invoices", "How to reset your invoice address. Sync is not involved.");
        var hits = await h.Kb.SearchAsync(KbReader.Customer, "How do I reset the sync?");
        Assert.Equal("Sync/Reset-sync", hits[0].Path);
        Assert.Contains(hits, x => x.Path == "Billing/Invoices");
        Assert.Equal("Sync/Reset-sync", (await h.Kb.SearchAsync(KbReader.Customer, "resync"))[0].Path);   // alias
        Assert.Empty(await h.Kb.SearchAsync(KbReader.Customer, "the and of"));
        Assert.Equal(new[] { "reset", "sync", "now" }, KbSearch.Terms("Reset-sync, now!"));

        // A second server (another store on the same database) sees the edit at once
        var otherServer = new KnowledgeStore(h.Factory);
        Assert.NotNull(await otherServer.ReadAsync(KbReader.Customer, "Billing/Invoices"));
        var invoices = await h.Kb.ReadAsync(KbReader.Staff, "Billing/Invoices");
        Assert.True((await h.Kb.DeleteAsync(approver, invoices!.PageId, invoices.RowVer)).Ok);
        Assert.Null(await otherServer.ReadAsync(KbReader.Customer, "Billing/Invoices"));
        Assert.Empty(await otherServer.SearchAsync(KbReader.Customer, "invoice"));

        // The deleted path can be used again
        Assert.True((await h.Kb.SaveAsync(approver, new KbEdit(null, "Billing/Invoices", "Invoices", "", "", "Customer", null, null, "New page."), null)).Ok);
    }

    [Fact]
    public async Task Stale_proposal_is_refused()
    {
        var h = await NewAsync();
        var approver = await h.Actor(h.StaffUser);
        int pageId = await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "First text.");

        int proposalId = await h.Kb.ProposeAsync(approver, new KbProposalDraft(KbProposalKind.EditPage, pageId, "Sync/Reset-sync", "Reset sync", "Customer", "Proposed text.", "Better.", null));

        // The page changes after the proposal was written
        var page = await h.Kb.ReadAsync(KbReader.Staff, "Sync/Reset-sync");
        Assert.True((await h.Kb.SaveAsync(approver, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Customer", null, null, "Changed by hand."), page.RowVer)).Ok);
        Assert.True((await h.Kb.ListProposalsAsync(approver, KbProposalState.Pending)).Single().BaseChanged);

        var applied = await h.Kb.ApplyAsync(approver, proposalId, null);
        Assert.Equal(KbSaveStatus.Conflict, applied.Status);
        Assert.Equal("Changed by hand.", (await h.Kb.ReadAsync(KbReader.Staff, "Sync/Reset-sync"))!.Markdown);
        Assert.Equal(KbProposalState.Stale, await h.QueryAsync(c => c.AdefHelpDeskKbProposal.Where(x => x.ProposalId == proposalId).Select(x => x.State).SingleAsync()));

        // A fresh proposal applies, and can be edited by the approver first
        int fresh = await h.Kb.ProposeAsync(approver, new KbProposalDraft(KbProposalKind.EditPage, pageId, "Sync/Reset-sync", "Reset sync", "Customer", "Proposed text.", "Better.", 12));
        page = await h.Kb.ReadAsync(KbReader.Staff, "Sync/Reset-sync");
        Assert.True((await h.Kb.ApplyAsync(approver, fresh, new KbEdit(pageId, page!.Path, "Reset sync", "", "", "Customer", null, null, "Proposed text, tidied."))).Ok);
        Assert.Equal("Proposed text, tidied.", (await h.Kb.ReadAsync(KbReader.Staff, "Sync/Reset-sync"))!.Markdown);

        // Applying twice, and people who may not apply
        Assert.Equal(KbSaveStatus.NotFound, (await h.Kb.ApplyAsync(approver, fresh, null)).Status);
        int third = await h.Kb.ProposeAsync(approver, new KbProposalDraft(KbProposalKind.NewPage, null, "New/Page", "New page", "Customer", "Text.", "Why.", null));
        var reader = TestData.AddUser(h.Db, "reader2");
        await h.QueryAsync(async c => { c.AdefHelpDeskUserRoles.Add(new AdefHelpDeskUserRoles { UserId = reader.UserId, RoleId = h.BillingRoleId }); return await c.SaveChangesAsync(); });
        Assert.Equal(KbSaveStatus.NotAllowed, (await h.Kb.ApplyAsync(await h.Actor(reader), third, null)).Status);
        var customer = await h.CustomerActor();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Kb.ProposeAsync(customer, new KbProposalDraft(KbProposalKind.NewPage, null, "X", "X", "Customer", "x", "x", null)));
        Assert.True(await h.Kb.RejectAsync(approver, third));

        // Rejecting something that was already decided says so, and changes nothing
        Assert.False(await h.Kb.RejectAsync(approver, third));
        Assert.False(await h.Kb.RejectAsync(approver, fresh));
        Assert.Equal(KbProposalState.Applied, await h.QueryAsync(c => c.AdefHelpDeskKbProposal.Where(x => x.ProposalId == fresh).Select(x => x.State).SingleAsync()));
        Assert.Null(await h.Kb.ReadAsync(KbReader.Staff, "New/Page"));
    }

    [Fact]
    public async Task Only_superusers_list_sites()
    {
        var h = await NewAsync();
        var admin = await h.Actor(h.Admin);
        var approver = await h.Actor(h.StaffUser);

        // An approver saves a page with a site address: it is not kept
        var created = await h.Kb.SaveAsync(approver, new KbEdit(null, "Sites/Shop", "Using the shop", "", "", "Customer", null, "https://shop.example.test", "How to use the shop."), null);
        Assert.True(created.Ok);
        Assert.Null((await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop"))!.ScreenHelpOrigin);

        // A superuser lists the site. Only an exact origin is accepted.
        var page = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        foreach (string bad in new[] { "https://shop.example.test/path", "https://*.example.test", "http://shop.example.test", "shop.example.test", "javascript:alert(1)" })
        {
            Assert.Equal(KbSaveStatus.Invalid, (await h.Kb.SaveAsync(admin, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Customer", null, bad, page.Markdown), page.RowVer)).Status);
        }
        var listed = await h.Kb.SaveAsync(admin, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Customer", null, "HTTPS://Shop.Example.Test/", page.Markdown), page.RowVer);
        Assert.True(listed.Ok, listed.Message);
        Assert.Equal("https://shop.example.test", (await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop"))!.ScreenHelpOrigin);

        // The approver saves, applies a proposal and restores: the address is unchanged each time
        page = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        var saved = await h.Kb.SaveAsync(approver, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Customer", null, "https://evil.example.test", "Edited by the approver."), page.RowVer);
        Assert.True(saved.Ok);
        Assert.Equal("https://shop.example.test", (await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop"))!.ScreenHelpOrigin);

        int proposal = await h.Kb.ProposeAsync(approver, new KbProposalDraft(KbProposalKind.EditPage, page.PageId, page.Path, page.Title, "Customer", "From a proposal.", "x", null));
        page = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        Assert.True((await h.Kb.ApplyAsync(approver, proposal, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Customer", null, "https://evil.example.test", "From a proposal."))).Ok);
        Assert.Equal("https://shop.example.test", (await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop"))!.ScreenHelpOrigin);

        // The oldest version had no address; restoring it as an approver keeps the current one
        var versions = await h.Kb.ListVersionsAsync(approver, page.PageId);
        var oldest = versions.OrderBy(x => x.VersionNumber).First();
        Assert.Null(oldest.ScreenHelpOrigin);
        page = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        Assert.True((await h.Kb.RestoreAsync(approver, page!.PageId, oldest.VersionNumber, page.RowVer)).Ok);
        Assert.Equal("https://shop.example.test", (await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop"))!.ScreenHelpOrigin);
    }
}
