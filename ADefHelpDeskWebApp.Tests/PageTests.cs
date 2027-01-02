using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Models;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.RegularExpressions;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>The pages, rendered by the whole application over HTTP, for visitors who really signed in.</summary>
[Collection("sql")]
public class PageTests(SqlServerFixture sql)
{
    private const string Password = "Test-Passw0rd!";

    private sealed class Site : IAsyncDisposable
    {
        public required WebApplicationFactory<Program> Factory { get; init; }
        public required NextGenHarness H { get; init; }

        /// <summary>A browser that signed in through the real sign-in page.</summary>
        public async Task<HttpClient> SignInAsync(AdefHelpDeskUsers user)
        {
            using (var scope = Factory.Services.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                if (await users.FindByNameAsync(user.Username) == null)
                {
                    var created = await users.CreateAsync(new ApplicationUser { UserName = user.Username, Email = user.Email, DisplayName = user.Username }, Password);
                    Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(x => x.Description)));
                }
            }

            var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            string form = await client.GetStringAsync("/Identity/Account/Login");
            string token = Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual("", token);

            var response = await client.PostAsync("/Identity/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Input.Email"] = user.Username, ["Input.Password"] = Password, ["Input.RememberMe"] = "false", ["__RequestVerificationToken"] = token,
            }));

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return client;
        }

        public async Task<string> PageAsync(HttpClient client, string path)
        {
            var response = await client.GetAsync(path);
            string html = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode}\n{html[..Math.Min(html.Length, 1500)]}");
            return WebUtility.HtmlDecode(html);
        }

        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    [Fact]
    public async Task The_addresses_of_styles_and_scripts_change_with_the_files()
    {
        await using var site = await StartAsync();
        string html = await site.PageAsync(site.Factory.CreateClient(), "/");

        var own = Regex.Matches(html, "<(?:link|script)[^>]*(?:href|src)=\"([^\"]+\\.(?:css|js)[^\"]*)\"").Select(x => x.Groups[1].Value).Where(x => !x.StartsWith("http")).ToList();

        Assert.Contains(own, x => x.StartsWith("_content/Radzen.Blazor/css/default.css"));
        Assert.Contains(own, x => x.StartsWith("js/opener-pairing.js"));
        Assert.All(own, x => Assert.Contains("?v=", x));
    }

    private async Task<Site> StartAsync(bool enabled = true)
    {
        string db = await sql.CreateDatabaseAsync();
        var h = new NextGenHarness(db, sql.StorageConnection);

        // Sign-in needs user names that look like email addresses
        await h.SetUpAsync(enabled);
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_Users SET Username = Username + '@example.test', Email = Username + '@example.test'"));
        await h.QueryAsync(async c =>
        {
            foreach (var user in await c.AdefHelpDeskUsers.AsNoTracking().ToListAsync())
            {
                if (user.UserId == h.Admin.UserId) { h.Admin.Username = user.Username; h.Admin.Email = user.Email; }
                if (user.UserId == h.StaffUser.UserId) { h.StaffUser.Username = user.Username; h.StaffUser.Email = user.Email; }
                if (user.UserId == h.Customer.UserId) { h.Customer.Username = user.Username; h.Customer.Email = user.Email; }
            }
            return 0;
        });

        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync. See [[Sync/Calendar]].");
        h.Ai.OnAnswer = FakeChatClient.SearchReadAnswer("sync", "Sync/Reset-sync", NextGenHarness.AnswerFromSync);

        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", db);
            builder.UseSetting("ConnectionStrings:LogTables", sql.StorageConnection);
            builder.UseSetting("LogTablePrefix", h.Storage.TablePrefix);
            builder.ConfigureServices(services =>
                services.AddSingleton<IAiClientProvider>(sp => new AiClientProvider(sp.GetRequiredService<NextGenSettings>(), _ => h.Ai)));
        });

        return new Site { Factory = factory, H = h };
    }

    [Theory]
    [InlineData("True", "Yes")]
    [InlineData("False", "No")]
    public async Task Email_page_shows_secure_connection(string saved, string label)
    {
        await using var site = await StartAsync();
        await site.H.QueryAsync(c => c.Database.ExecuteSqlAsync($"UPDATE ADefHelpDesk_Settings SET SettingValue = {saved} WHERE SettingName = 'SMTPSecure'"));

        string html = await site.PageAsync(await site.SignInAsync(site.H.Admin), "/emailadmin");

        // The row, with the saved value selected
        string row = Regex.Match(html, "Secure connection \\(TLS\\).*?</tr>", RegexOptions.Singleline).Value;
        string selected = Regex.Match(row, "aria-checked=\"true\".*?rz-radiobutton-label[^>]*>\\s*([^<]+?)\\s*<", RegexOptions.Singleline).Groups[1].Value;
        Assert.True(selected == label, row);
    }

    [Fact]
    public async Task Mode_on_shows_one_box_to_signed_in_customers()
    {
        await using var site = await StartAsync();
        var anonymous = site.Factory.CreateClient();

        // A signed-out visitor is asked to sign in
        string home = await site.PageAsync(anonymous, "/");
        Assert.Contains("How can we help you today?", home);
        Assert.Contains("Please sign in to ask a question.", home);
        Assert.DoesNotContain("ng-chat-box", home);

        // A signed-in customer sees one box
        var customer = await site.SignInAsync(site.H.Customer);
        home = await site.PageAsync(customer, "/");
        Assert.Contains("How can we help you today?", home);
        Assert.Contains("ng-chat-box", home);
        Assert.DoesNotContain("Please sign in to ask a question.", home);

        // A conversation: the page shows it with its answer, source and buttons
        var start = await site.Factory.Services.GetRequiredService<IConversationService>()
            .StartAsync(await site.H.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");
        Assert.Equal(TurnStatus.Answered, start.Status);
        string conversation = await site.PageAsync(customer, "/?conversation=" + start.TaskId);
        Assert.Contains("My calendar is not syncing", conversation);
        Assert.Contains("Reset sync", conversation);
        Assert.Contains("That solved it", conversation);
        Assert.Contains("Send to the team", conversation);
        Assert.Contains("9 of 10 replies left", conversation);

        // Another customer cannot open it
        var other = TestData.AddUser(site.H.Db, "other@example.test");
        await site.H.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_Users SET Username = 'other@example.test', Email = 'other@example.test' WHERE UserID = {0}", other.UserId));
        other.Username = "other@example.test";
        string notMine = await site.PageAsync(await site.SignInAsync(other), "/?conversation=" + start.TaskId);
        Assert.DoesNotContain("My calendar is not syncing", notMine);

        // An old password link still opens the ticket, signed out, with the mode on
        var ticket = await site.H.Ticket(start.TaskId!.Value);
        string link = await site.PageAsync(anonymous, $"/{ticket.TaskId}/{ticket.TicketPassword}");
        Assert.DoesNotContain("Please sign in to ask a question.", link);

        // Customers do not get the staff pages
        Assert.Contains("Only staff", await site.PageAsync(customer, "/knowledgebase"));
        Assert.Contains("Must be a Super Administrator", await site.PageAsync(customer, "/nextgensettings"));
        Assert.Contains("Must be a Super Administrator", await site.PageAsync(customer, "/roleconflicts"));
        Assert.Contains("MCP Tokens", await site.PageAsync(customer, "/mcptokens"));
        Assert.DoesNotContain("Administrator tools", await site.PageAsync(customer, "/mcptokens"));

        // The privacy statement gains the AI text while the mode is on
        var settings = site.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<ApplicationSettingsController>();
        string privacy = settings.GetPrivacyStatement().privacyStatement;
        Assert.Contains("Our AI assistant", privacy);
        Assert.Contains("answered by AI Assistant, an AI assistant", privacy);
        Assert.Contains("to OpenAI to write the answer", privacy);
        Assert.True(privacy.IndexOf("Our AI assistant") < privacy.IndexOf("<h4>Security</h4>"));

        await site.H.Settings.SetAsync(NextGenSettings.Enabled, "False");
        site.Factory.Services.GetRequiredService<NextGenSettings>().Refresh();
        Assert.DoesNotContain("Our AI assistant", settings.GetPrivacyStatement().privacyStatement);

        // With the mode off, the home page is the ticket form again
        home = await site.PageAsync(customer, "/");
        Assert.DoesNotContain("ng-chat-box", home);
    }

    [Fact]
    public async Task Help_guides_render_and_their_links_work()
    {
        await using var site = await StartAsync();
        var anonymous = site.Factory.CreateClient();

        string list = await site.PageAsync(anonymous, "/help");
        Assert.Contains("help/customers", list);
        Assert.Contains("help/administrators", list);
        Assert.Contains("href=\"help/administrators\"", await site.PageAsync(await site.SignInAsync(site.H.StaffUser), "/tickets"));

        // Each page has its own video on YouTube
        foreach (var (page, video) in new[] { ("/help", "EqYAjiQIxBo"), ("/help/customers", "UTqwdtt7qXg"), ("/help/administrators", "sZviapruHuw") })
        {
            string html = await site.PageAsync(anonymous, page);
            Assert.Equal($"https://www.youtube-nocookie.com/embed/{video}", Regex.Match(html, "<iframe[^>]* src=\"([^\"]+)\"").Groups[1].Value);
        }

        foreach (string guide in new[] { "customers", "administrators" })
        {
            string html = await site.PageAsync(anonymous, "/help/" + guide);
            Assert.DoesNotContain(".md\"", html);
            Assert.DoesNotContain(HelpGuides.PublicImages, html); // the site's own copies, not the public ones

            var images = Regex.Matches(html, "src=\"(help/images/[^\"]+)\"").Select(x => x.Groups[1].Value).Distinct().ToList();
            Assert.NotEmpty(images);

            foreach (string image in images)
            {
                var response = await anonymous.GetAsync("/" + image);
                Assert.True(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "image/png", image);
            }

            var anchors = Regex.Matches(html, $"href=\"help/{guide}#([^\"]+)\"").Select(x => x.Groups[1].Value).Distinct().ToList();
            Assert.NotEmpty(anchors);
            Assert.All(anchors, anchor => Assert.Contains($"id=\"{anchor}\"", html));
        }
    }

    [Fact]
    public async Task Staff_and_administrator_pages_render()
    {
        await using var site = await StartAsync();
        var admin = await site.SignInAsync(site.H.Admin);
        var staff = await site.SignInAsync(site.H.StaffUser);

        // An escalated conversation with a staff thread, a draft and a proposal
        var conversations = site.Factory.Services.GetRequiredService<IConversationService>();
        var customer = await site.H.CustomerActor();
        int id = (await conversations.StartAsync(customer, Guid.NewGuid(), "My calendar is not syncing")).TaskId!.Value;
        Assert.True(await conversations.EscalateAsync(customer, id, EscalateReason.CustomerAsked));
        site.H.Ai.OnStaff = _ => FakeChatClient.Text("""
            {"reply":"Thanks, I drafted the answer.","draft":{"subject":"Your calendar","bodyMarkdown":"Turn sync off and on."},
             "proposal":{"kind":"NewPage","path":"Sync/Calendar","title":"Calendar sync","audience":"Customer","markdown":"Turn sync off and on.","reason":"Asked in a ticket."}}
            """);
        await site.Factory.Services.GetRequiredService<ADefHelpDeskWebApp.NextGen.Staff.IStaffAssistService>()
            .SendAsync(await site.H.Actor(site.H.StaffUser), id, "Tell them to turn sync off and on.", Array.Empty<ADefHelpDeskWebApp.NextGen.Staff.StaffFile>());

        // Super Administrator pages
        string settings = await site.PageAsync(admin, "/nextgensettings");
        Assert.Contains("Next Generation App mode", settings);
        Assert.Contains("Before it can be turned on", settings);
        Assert.Contains("A key is set. Type to replace it.", settings);
        Assert.Contains("Help with the site address", settings);
        Assert.DoesNotContain("test-key", settings);   // the AI key never reaches the browser

        Assert.Contains("Catch-all", await site.PageAsync(admin, "/userassignmentroles"));
        Assert.Contains("Compare descriptions", await site.PageAsync(admin, "/roleconflicts"));
        Assert.Contains("System Logs", await site.PageAsync(admin, "/systemlogs"));
        Assert.Contains("Administrator tools", await site.PageAsync(admin, "/mcptokens"));

        // Staff pages
        string kb = await site.PageAsync(staff, "/knowledgebase?page=Sync/Reset-sync");
        Assert.Contains("Open Settings, then Reset sync.", kb);
        Assert.Contains("Sync/Calendar (create this page)", kb);
        Assert.Contains("New page", kb);   // this staff member may edit
        Assert.Contains("There is no page at", await site.PageAsync(staff, "/knowledgebase?page=Missing/Page"));

        string proposals = await site.PageAsync(staff, "/knowledgeproposals");
        Assert.Contains("Calendar sync", proposals);
        Assert.Contains("Asked in a ticket.", proposals);
        Assert.Contains("Apply", proposals);

        // The ticket list starts with My departments and shows the AI badge
        string tickets = await site.PageAsync(staff, "/tickets");
        Assert.Contains("My departments", tickets);
        Assert.Contains("All tickets", tickets);

        // The address of a ticket renders for staff (the ticket itself opens in a dialog once the browser connects)
        await site.PageAsync(staff, "/tickets/" + id);
    }

    [Fact]
    public async Task My_departments_and_all_tickets()
    {
        await using var site = await StartAsync();
        var h = site.H;

        // Tickets: in the staff member's role, in another role, unassigned, and one the AI is still answering
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("DELETE FROM ADefHelpDesk_UserRoles WHERE RoleID = {0}", h.BillingRoleId));
        var mine = TestData.AddTicket(h.Db, roleId: h.CatchAllRoleId, description: "In my role");
        var theirs = TestData.AddTicket(h.Db, roleId: h.BillingRoleId, description: "In another role");
        var unassigned = TestData.AddTicket(h.Db, roleId: 0, description: "Unassigned");
        int chatting = (await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "Still with the AI")).TaskId!.Value;

        TaskSearchResult Search(bool myDepartments, int isAdmin = 1, int userId = 0) => TaskController.SearchTasks(new SearchTaskParameters
        {
            searchText = "", myDepartments = myDepartments, selectedTreeNodes = new List<int>(), rowsPerPage = 50, pageNumber = 1, sortField = "taskId", sortOrder = "asc",
        }, userId == 0 ? h.StaffUser.UserId : userId, isAdmin, h.Db);

        // My departments: my role's tickets, plus unassigned ones the AI is not still answering
        var department = Search(true);
        Assert.Equal(new[] { mine.TaskId, unassigned.TaskId }, department.taskList.Select(x => x.taskId!.Value));
        Assert.Equal(2, department.totalRows);

        // All tickets shows every ticket: nobody loses access
        var all = Search(false);
        Assert.Equal(new[] { mine.TaskId, theirs.TaskId, unassigned.TaskId, chatting }, all.taskList.Select(x => x.taskId!.Value));

        // The AI's name stands in for the role while the AI is answering
        var ai = all.taskList.Single(x => x.taskId == chatting);
        Assert.Equal("Chatting", ai.aiState);
        Assert.Equal("AI Assistant", ai.assignedRoleName);

        // A customer still sees only their own tickets, whatever is asked
        var own = Search(true, isAdmin: 0, userId: h.Customer.UserId);
        Assert.Equal(new[] { chatting }, own.taskList.Select(x => x.taskId!.Value));

        // Searches return the same tickets as before: text, status, sort and paging
        Assert.Equal(new[] { theirs.TaskId }, TaskController.SearchTasks(new SearchTaskParameters
        {
            searchText = "another", status = "New", selectedTreeNodes = new List<int>(), rowsPerPage = 10, pageNumber = 1,
        }, h.StaffUser.UserId, 1, h.Db).taskList.Select(x => x.taskId!.Value));

        var paged = TaskController.SearchTasks(new SearchTaskParameters
        {
            searchText = "", sortField = "taskId", sortOrder = "desc", selectedTreeNodes = new List<int>(), rowsPerPage = 2, pageNumber = 2,
        }, h.StaffUser.UserId, 1, h.Db);
        Assert.Equal(4, paged.totalRows);
        Assert.Equal(new[] { theirs.TaskId, mine.TaskId }, paged.taskList.Select(x => x.taskId!.Value));
    }
}
