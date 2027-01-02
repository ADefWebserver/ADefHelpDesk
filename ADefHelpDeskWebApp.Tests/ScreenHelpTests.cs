using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using ADefHelpDeskWebApp.NextGen.ScreenHelp;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ADefHelpDeskWebApp.Tests;

[Collection("sql")]
public class ScreenHelpTests(SqlServerFixture sql)
{
    private const string HelpDesk = "https://helpdesk.example.test";
    private const string Shop = "https://shop.example.test";

    private async Task<NextGenHarness> NewAsync()
    {
        var h = await new NextGenHarness(await sql.CreateDatabaseAsync(), sql.StorageConnection).SetUpAsync();
        await h.Settings.SetAsync(NextGenSettings.McpScreenHelpEnabled, "True");
        await h.AddPageAsync("Help-desk/Using-this-help-desk", "Using this help desk", "How to use the help desk.", origin: HelpDesk);
        await h.AddPageAsync("Sites/Shop", "Using the shop", "How to use the shop.", origin: Shop);
        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync.");
        h.Ai.OnAnswer = FakeChatClient.SearchReadAnswer("sync", "Sync/Reset-sync", NextGenHarness.AnswerFromSync);
        return h;
    }

    private static async Task<int> ChatAsync(NextGenHarness h)
    {
        var start = await h.Conversations.StartAsync(await h.CustomerActor(), Guid.NewGuid(), "My calendar is not syncing");
        Assert.Equal(TurnStatus.Answered, start.Status);
        return start.TaskId!.Value;
    }

    private static Task<ScreenGrant> GrantAsync(NextGenHarness h, HelpDeskActor actor, int taskId, string site) =>
        h.ScreenHelp.GrantAsync(actor, taskId, site, "203.0.113.7", "TestBrowser/1.0", ScreenText.ConsentTextVersion);

    [Fact]
    public async Task Consent_needs_a_record()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        int id = await ChatAsync(h);

        // The record cannot be written: no permission, no session, no page tools
        h.LogStore.FailConsent = true;
        var refused = await GrantAsync(h, customer, id, HelpDesk);
        Assert.False(refused.Ok);
        Assert.Contains("could not be recorded", refused.Message);
        Assert.Null(await h.ScreenHelp.ActiveAsync(customer, id));
        Assert.Equal(0, await h.QueryAsync(c => c.AdefHelpDeskAiScreenSession.CountAsync()));
        Assert.Empty(await h.ScreenHelp.ToolsAsync(customer, id, HelpDesk));
        Assert.Contains("not allowed", await h.ScreenHelp.InvokeAsync(customer, id, "page_outline", "{}"));

        // The AI gets no page tools either
        IList<AITool>? offered = null;
        h.Ai.OnAnswer = messages => FakeChatClient.Text(NextGenHarness.AnswerFromSync);
        var spy = new ToolSpy(h.Ai, tools => offered = tools);
        await new SupportAgent(new AiClientProvider(h.Settings, _ => spy), h.Kb, h.Settings, h.AiLog, h.Config, h.ScreenHelp)
            .AnswerAsync(new AgentRequest(customer, id, new[] { new ChatTurn(MessageAuthor.Customer, "help") }, null));
        Assert.DoesNotContain(offered!, x => x.Name.StartsWith("page_"));

        // With a stored record: 30 minutes, and the record holds the site, the user, the IP address, the browser and the time
        h.LogStore.FailConsent = false;
        var granted = await GrantAsync(h, customer, id, HelpDesk);
        Assert.True(granted.Ok, granted.Message);
        Assert.Null(granted.PairingCode);   // the help desk itself needs no code
        Assert.InRange((granted.UntilUtc!.Value - DateTime.UtcNow).TotalMinutes, 29, 30.1);

        var record = Assert.Single(h.LogStore.Consents);
        Assert.Equal(HelpDesk, record.SiteOrigin);
        Assert.Equal("203.0.113.7", record.IpAddress);
        Assert.Equal("TestBrowser/1.0", record.UserAgent);
        Assert.Equal(h.Customer.UserId, record.UserId);
        Assert.Equal(h.Customer.Username, record.UserName);
        Assert.Equal(id, record.TaskId);
        Assert.True(record.Accepted);
        Assert.Equal(ScreenText.ConsentTextVersion, record.TextVersion);

        // Now the AI is offered the page tools, and a command reaches the customer's page
        Assert.Equal(ScreenHelpService.Tools.OrderBy(x => x), (await h.ScreenHelp.ToolsAsync(customer, id, HelpDesk)).Select(x => x.Name).OrderBy(x => x));
        var ran = new List<string>();
        Func<string, string, Task<string>> page = (tool, args) => { ran.Add(tool + args); return Task.FromResult("{\"ok\":true}"); };
        h.Hub.Register(id, page);
        Assert.Equal("{\"ok\":true}", await h.ScreenHelp.InvokeAsync(customer, id, "page_highlight", "{\"id\":\"nav-my-tickets\"}"));
        Assert.Single(ran);
        Assert.Contains("no such page tool", await h.ScreenHelp.InvokeAsync(customer, id, "run_script", "{}"));

        // Only the customer's own conversation
        var other = TestData.AddUser(h.Db, "other3");
        Assert.False((await GrantAsync(h, await h.Actor(other), id, HelpDesk)).Ok);
        Assert.Contains("not allowed", await h.ScreenHelp.InvokeAsync(await h.Actor(other), id, "page_outline", "{}"));

        // Stop ends it at once
        await h.ScreenHelp.RevokeAsync(customer, id);
        Assert.Null(await h.ScreenHelp.ActiveAsync(customer, id));
        Assert.Contains("not allowed", await h.ScreenHelp.InvokeAsync(customer, id, "page_outline", "{}"));
        Assert.Single(ran);

        // It also ends when the conversation is solved or sent to the team
        Assert.True((await GrantAsync(h, customer, id, HelpDesk)).Ok);
        Assert.True(await h.Conversations.EscalateAsync(customer, id, EscalateReason.CustomerAsked));
        Assert.Null(await h.ScreenHelp.ActiveAsync(customer, id));
        Assert.False((await GrantAsync(h, customer, id, HelpDesk)).Ok);   // no longer with the AI
    }

    [Theory]
    [InlineData("page_click", "{\"ok\":true}", true)]
    [InlineData("page_click", "{\"ok\":false,\"error\":\"Not on this page.\"}", false)]
    [InlineData("page_outline", "{\"ok\":true,\"controls\":[]}", false)]
    public async Task Page_action_needs_no_source(string tool, string result, bool helped)
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        int id = await ChatAsync(h);
        Assert.True((await GrantAsync(h, customer, id, HelpDesk)).Ok);
        h.Hub.Register(id, (_, _) => Task.FromResult(result));

        // The AI uses the page and reads no help page
        h.Ai.OnAnswer = messages => FakeChatClient.ToolResults(messages) == 0
            ? (tool == "page_outline" ? FakeChatClient.Call(tool) : FakeChatClient.Call(tool, ("id", "open")))
            : FakeChatClient.Text("""{"answerMarkdown":"I opened it for you.","answered":true,"sourcePaths":[],"suggestedNextStep":null,"isEnglish":true}""");
        var reply = await new SupportAgent(new AiClientProvider(h.Settings, _ => h.Ai), h.Kb, h.Settings, h.AiLog, h.Config, h.ScreenHelp)
            .AnswerAsync(new AgentRequest(customer, id, new[] { new ChatTurn(MessageAuthor.Customer, "Please open it") }, HelpDesk));

        Assert.Equal(helped, reply.Answered);
        Assert.Equal(!helped, reply.AnswerMarkdown.Contains("could not find this in our help pages"));
        Assert.Empty(reply.SourcePaths);
    }

    [Fact]
    public async Task Withdrawing_a_called_off_start_leaves_a_newer_approval()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        int id = await ChatAsync(h);

        var first = await GrantAsync(h, customer, id, HelpDesk);
        var second = await GrantAsync(h, customer, id, HelpDesk);
        Assert.NotEqual(first.SessionId, second.SessionId);

        // The late step of the first start must not end the second
        await h.ScreenHelp.WithdrawAsync(customer, id, first.SessionId);
        Assert.Equal(second.SessionId, (await h.ScreenHelp.ActiveAsync(customer, id))?.SessionId);

        // Nobody else can end it
        await h.ScreenHelp.WithdrawAsync(await h.Actor(h.Admin), id, second.SessionId);
        Assert.NotNull(await h.ScreenHelp.ActiveAsync(customer, id));

        await h.ScreenHelp.WithdrawAsync(customer, id, second.SessionId);
        Assert.Null(await h.ScreenHelp.ActiveAsync(customer, id));
    }

    [Fact]
    public void Consent_text_has_a_new_version()
    {
        // The version is stored with every approval. When this text changes, change the version too, then this test
        Assert.Equal("2027-01-01", ScreenText.ConsentTextVersion);
        Assert.Equal("Dana would like to help you on https://shop.example.test: highlight things, move between pages and fill in fields. " +
            "It sees the page's headings and the names of its buttons and fields, not what you typed. It can't see your passwords, other websites or other programs. " +
            "You can stop it at any time. We record this approval with your IP address.", ScreenText.Consent("Dana", Shop));
    }

    [Fact]
    public async Task Screen_help_needs_a_listed_site()
    {
        var h = await NewAsync();
        var customer = await h.CustomerActor();
        var admin = await h.Actor(h.Admin);
        int id = await ChatAsync(h);

        var sites = await h.ScreenHelp.ListSitesAsync();
        Assert.Equal(new[] { HelpDesk, Shop }, sites.Select(x => x.Origin));
        Assert.True(sites[0].IsHelpDesk);
        Assert.False(sites[1].IsHelpDesk);

        // An unlisted site, a look-alike, and a path on a listed site
        foreach (string site in new[] { "https://evil.example.test", "https://shop.example.test.evil.test", "https://shop.example.test/admin", "http://shop.example.test", "" })
        {
            Assert.False((await GrantAsync(h, customer, id, site)).Ok, site);
        }
        Assert.Empty(h.LogStore.Consents);

        // A page that is Internal does not list its site
        await h.AddPageAsync("Sites/Intranet", "Intranet", "Internal only.", audience: "Internal", origin: "https://intranet.example.test");
        Assert.False((await GrantAsync(h, customer, id, "https://intranet.example.test")).Ok);

        // A deleted page does not list its site
        var shopPage = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        Assert.True((await h.Kb.DeleteAsync(admin, shopPage!.PageId, shopPage.RowVer)).Ok);
        Assert.False((await GrantAsync(h, customer, id, Shop)).Ok);
        Assert.DoesNotContain(await h.ScreenHelp.ListSitesAsync(), x => x.Origin == Shop);

        // The page changes during a session: the running session stops on the next command
        Assert.True((await GrantAsync(h, customer, id, HelpDesk)).Ok);
        int calls = 0;
        h.Hub.Register(id, (tool, args) => { calls++; return Task.FromResult("{\"ok\":true}"); });
        Assert.Equal("{\"ok\":true}", await h.ScreenHelp.InvokeAsync(customer, id, "page_outline", "{}"));

        var page = await h.Kb.ReadAsync(KbReader.Staff, "Help-desk/Using-this-help-desk");
        Assert.True((await h.Kb.SaveAsync(admin, new KbEdit(page!.PageId, page.Path, page.Title, "", "", "Internal", null, page.ScreenHelpOrigin, page.Markdown), page.RowVer)).Ok);

        Assert.Contains("not allowed", await h.ScreenHelp.InvokeAsync(customer, id, "page_outline", "{}"));
        Assert.Equal(1, calls);
        Assert.Null(await h.ScreenHelp.ActiveAsync(customer, id));
        Assert.NotNull(await h.QueryAsync(c => c.AdefHelpDeskAiScreenSession.Where(x => x.TaskId == id).Select(x => x.EndedUtc).FirstAsync()));

        // With the switch off, no site is listed at all
        await h.Settings.SetAsync(NextGenSettings.McpScreenHelpEnabled, "False");
        Assert.Empty(await h.ScreenHelp.ListSitesAsync());
    }

    [Fact]
    public async Task Pairing_code_works_once()
    {
        string db = await sql.CreateDatabaseAsync();
        var h = await new NextGenHarness(db, sql.StorageConnection).SetUpAsync();
        await h.Settings.SetAsync(NextGenSettings.McpScreenHelpEnabled, "True");
        await h.AddPageAsync("Sites/Shop", "Using the shop", "How to use the shop.", origin: Shop);
        await h.AddPageAsync("Sync/Reset-sync", "Reset sync", "Open Settings, then Reset sync.");
        h.Ai.OnAnswer = FakeChatClient.SearchReadAnswer("sync", "Sync/Reset-sync", NextGenHarness.AnswerFromSync);
        var customer = await h.CustomerActor();

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", db);
            builder.UseSetting("ConnectionStrings:LogTables", sql.StorageConnection);
            builder.UseSetting("LogTablePrefix", h.Storage.TablePrefix);
        });
        var client = factory.CreateClient();
        var screenHelp = factory.Services.GetRequiredService<IScreenHelpService>();

        async Task<HttpResponseMessage> Connect(string code, string? origin)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/screen-help/connect") { Content = JsonContent.Create(new { code }) };
            if (origin != null)
            {
                request.Headers.Add("Origin", origin);
            }
            return await client.SendAsync(request);
        }

        HttpRequestMessage With(HttpMethod method, string path, string token, object? body = null)
        {
            var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Origin", Shop);
            return request;
        }

        int id = await ChatAsync(h);
        var grant = await screenHelp.GrantAsync(customer, id, Shop, "203.0.113.7", "TestBrowser/1.0", ScreenText.ConsentTextVersion);
        Assert.True(grant.Ok, grant.Message);
        Assert.NotNull(grant.PairingCode);

        // The code is stored only as a hash
        Assert.DoesNotContain(grant.PairingCode!, JsonSerializer.Serialize(await h.QueryAsync(c => c.AdefHelpDeskAiScreenSession.AsNoTracking().ToListAsync())));

        // From another origin, without an origin, and a wrong code: 403, and the code is still unused
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(grant.PairingCode!, "https://evil.example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(grant.PairingCode!, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect("not-the-code", Shop)).StatusCode);

        // Cross-origin access is allowed for the listed origin only, without cookies
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/screen-help/connect");
        preflight.Headers.Add("Origin", Shop);
        var allowed = await client.SendAsync(preflight);
        Assert.Equal(Shop, allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(allowed.Headers.Contains("Access-Control-Allow-Credentials"));
        var evil = new HttpRequestMessage(HttpMethod.Options, "/screen-help/connect");
        evil.Headers.Add("Origin", "https://evil.example.test");
        Assert.False((await client.SendAsync(evil)).Headers.Contains("Access-Control-Allow-Origin"));

        // The first valid use connects
        var connected = await Connect(grant.PairingCode!, Shop);
        Assert.Equal(HttpStatusCode.OK, connected.StatusCode);
        var session = await connected.Content.ReadFromJsonAsync<JsonElement>();
        string token = session.GetProperty("token").GetString()!;
        Assert.Equal("AI Assistant", session.GetProperty("aiName").GetString());

        // The same code twice: 403
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(grant.PairingCode!, Shop)).StatusCode);

        // A command travels to the site and its result comes back, as untrusted data
        var invoke = Task.Run(() => screenHelp.InvokeAsync(customer, id, "page_highlight", "{\"id\":\"buy\",\"message\":\"Click here\"}"));
        var next = await client.SendAsync(With(HttpMethod.Get, "/screen-help/next", token));
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var command = await next.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("page_highlight", command.GetProperty("tool").GetString());
        Assert.Equal("buy", command.GetProperty("arguments").GetProperty("id").GetString());

        var posted = await client.SendAsync(With(HttpMethod.Post, "/screen-help/result", token, new { commandId = command.GetProperty("commandId").GetInt64(), result = new { ok = true } }));
        Assert.Equal(HttpStatusCode.NoContent, posted.StatusCode);
        string result = await invoke;
        Assert.Contains("<page_result>", result);
        Assert.Contains("\"ok\":true", result);

        // The token only reaches this session's own commands: not the chat, tickets or the API
        Assert.NotEqual(HttpStatusCode.OK, (await client.SendAsync(With(HttpMethod.Post, "/mcp/customer", token, new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(With(HttpMethod.Get, "/screen-help/next", "another-token"))).StatusCode);

        // The site is taken off its page: the session stops at once
        var page = await h.Kb.ReadAsync(KbReader.Staff, "Sites/Shop");
        Assert.True((await factory.Services.GetRequiredService<IKnowledgeStore>().DeleteAsync(await h.Actor(h.Admin), page!.PageId, page.RowVer)).Ok);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(With(HttpMethod.Get, "/screen-help/next", token))).StatusCode);
        Assert.Null(await screenHelp.ActiveAsync(customer, id));

        // After 2 minutes an unused code no longer connects
        await h.AddPageAsync("Sites/Shop", "Using the shop", "How to use the shop.", origin: Shop);
        var late = await screenHelp.GrantAsync(customer, id, Shop, "203.0.113.7", "TestBrowser/1.0", ScreenText.ConsentTextVersion);
        Assert.True(late.Ok, late.Message);
        Assert.Contains("couldn't connect to " + Shop, await screenHelp.InvokeAsync(customer, id, "page_outline", "{}"));   // the site never connected
        await h.QueryAsync(c => c.Database.ExecuteSqlRawAsync("UPDATE ADefHelpDesk_AiScreenSession SET CodeExpiresUtc = {0} WHERE EndedUtc IS NULL", DateTime.UtcNow.AddSeconds(-1)));
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(late.PairingCode!, Shop)).StatusCode);

        // Stop from the site's bar
        var again = await screenHelp.GrantAsync(customer, id, Shop, "203.0.113.7", "TestBrowser/1.0", ScreenText.ConsentTextVersion);
        var reconnected = await (await Connect(again.PairingCode!, Shop)).Content.ReadFromJsonAsync<JsonElement>();
        string secondToken = reconnected.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(With(HttpMethod.Post, "/screen-help/stop", secondToken))).StatusCode);
        Assert.Null(await screenHelp.ActiveAsync(customer, id));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(With(HttpMethod.Get, "/screen-help/next", secondToken))).StatusCode);
    }

    /// <summary>Records the tools offered to the model.</summary>
    private sealed class ToolSpy(IChatClient inner, Action<IList<AITool>> seen) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            seen(options?.Tools ?? new List<AITool>());
            return inner.GetResponseAsync(messages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
