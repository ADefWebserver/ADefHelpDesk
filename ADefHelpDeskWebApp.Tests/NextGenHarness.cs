using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.NextGen;
using ADefHelpDeskWebApp.NextGen.Ai;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using ADefHelpDeskWebApp.NextGen.ScreenHelp;
using ADefHelpDeskWebApp.NextGen.Staff;
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ADefHelpDeskWebApp.Tests;

public sealed class TestDbFactory(string connection) : IDbContextFactory<ADefHelpDeskContext>
{
    public ADefHelpDeskContext CreateDbContext() => SqlServerFixture.Context(connection);
}

/// <summary>A scripted AI. No test calls a real provider.</summary>
public sealed class FakeChatClient : IChatClient
{
    /// <summary>Answers for the customer chat. Gets the messages so far.</summary>
    public Func<IReadOnlyList<ChatMessage>, ChatResponse> OnAnswer { get; set; } =
        _ => Text("""{"answerMarkdown":"I could not find that.","answered":false,"sourcePaths":[],"suggestedNextStep":null,"isEnglish":true}""");
    public Func<IReadOnlyList<ChatMessage>, ChatResponse> OnRoute { get; set; } = _ => Text("""{"roleId":-5,"reason":"none","summary":"A summary."}""");
    public Func<IReadOnlyList<ChatMessage>, ChatResponse> OnStaff { get; set; } = _ => Text("""{"reply":"Understood.","draft":null,"proposal":null}""");
    public Func<IReadOnlyList<ChatMessage>, ChatResponse> OnOther { get; set; } = _ => Text("{}");

    public int AnswerCalls;
    public int RouteCalls;

    public static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text))
    {
        Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 },
    };

    public static ChatResponse Call(string name, params (string Key, object? Value)[] arguments) =>
        new(new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionCallContent(Guid.NewGuid().ToString("N"), name, arguments.ToDictionary(x => x.Key, x => x.Value)),
        }))
        { Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 10 } };

    public static int ToolResults(IReadOnlyList<ChatMessage> messages) =>
        messages.SelectMany(x => x.Contents).OfType<FunctionResultContent>().Count();

    /// <summary>Searches, reads one page, then answers from it.</summary>
    public static Func<IReadOnlyList<ChatMessage>, ChatResponse> SearchReadAnswer(string query, string path, string answerJson) => messages =>
        ToolResults(messages) switch
        {
            0 => Call("kb_search", ("query", query)),
            1 => Call("kb_read", ("path", path)),
            _ => Text(answerJson),
        };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        string system = list.FirstOrDefault(x => x.Role == ChatRole.System)?.Text ?? "";

        if (system.StartsWith("You route help desk tickets"))
        {
            Interlocked.Increment(ref RouteCalls);
            return Task.FromResult(OnRoute(list));
        }

        if (system.Contains("talking with a staff member"))
        {
            return Task.FromResult(OnStaff(list));
        }

        if (system.Contains("You help signed-in customers"))
        {
            Interlocked.Increment(ref AnswerCalls);
            return Task.FromResult(OnAnswer(list));
        }

        return Task.FromResult(OnOther(list));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}

/// <summary>All Next Generation services wired together by hand, on one test database.</summary>
public sealed class NextGenHarness
{
    public string Db { get; }
    public IConfiguration Config { get; }
    public FakeChatClient Ai { get; } = new();
    public FixedLogStorageSettings Storage { get; }
    public TableLogStore TableStore { get; }
    public FaultyLogStore LogStore { get; }
    public TestDbFactory Factory { get; }
    public NextGenSettings Settings { get; }
    public AiRoleService Roles { get; }
    public KnowledgeStore Kb { get; }
    public AiLogWriter AiLog { get; }
    public AiClientProvider Clients { get; }
    public SupportAgent Agent { get; }
    public TicketRouter Router { get; }
    public TicketLifecycle Lifecycle { get; }
    public ConversationService Conversations { get; }
    public StaffAssistService Staff { get; }
    public NextGenWorker Worker { get; }
    public ActorResolver Actors { get; }
    public InsightsJob Insights { get; }
    public PageToolHub Hub { get; } = new();
    public ScreenHelpService ScreenHelp { get; }

    public AdefHelpDeskUsers Admin { get; private set; } = null!;
    public AdefHelpDeskUsers StaffUser { get; private set; } = null!;
    public AdefHelpDeskUsers Customer { get; private set; } = null!;
    public int CatchAllRoleId { get; private set; }
    public int BillingRoleId { get; private set; }

    public NextGenHarness(string db, string storageConnection)
    {
        Db = db;
        Config = TestHost.Config(db);
        Factory = new TestDbFactory(db);
        Storage = TestHost.Storage(storageConnection);
        TableStore = new TableLogStore(Storage);
        LogStore = new FaultyLogStore(TableStore);
        Settings = new NextGenSettings(Config);
        Roles = new AiRoleService(Factory);
        Kb = new KnowledgeStore(Factory);
        AiLog = new AiLogWriter(LogStore, Factory);
        Clients = new AiClientProvider(Settings, _ => Ai);
        ScreenHelp = new ScreenHelpService(Factory, Settings, Kb, LogStore, Hub, Config);
        Agent = new SupportAgent(Clients, Kb, Settings, AiLog, Config, ScreenHelp);
        Router = new TicketRouter(Clients, Roles, Settings, Factory, AiLog, Config);
        Lifecycle = new TicketLifecycle(Factory, Settings, Router, Roles, Config);
        Conversations = new ConversationService(Factory, Settings, Agent, Lifecycle, Kb, Config);
        Staff = new StaffAssistService(Factory, Settings, Clients, Kb, AiLog, Config);
        Insights = new InsightsJob(Factory, Settings, Clients, Kb, LogStore, Config);
        Worker = new NextGenWorker(Factory, Settings, Lifecycle, AiLog, new UpgradeGate(Config), Config, NullLogger<NextGenWorker>.Instance, Insights);
        Actors = new ActorResolver(Factory);

        // The existing static controller methods reach the lifecycle through this
        NextGenServices.Lifecycle = Lifecycle;
    }

    /// <summary>Users, roles (a catch-all with a member, and Billing), an AI connection, and the mode switched on.</summary>
    public async Task<NextGenHarness> SetUpAsync(bool enabled = true)
    {
        Admin = TestData.AddUser(Db, "admin" + Guid.NewGuid().ToString("N")[..6], superUser: true);
        StaffUser = TestData.AddUser(Db, "staff" + Guid.NewGuid().ToString("N")[..6]);
        Customer = TestData.AddUser(Db, "cust" + Guid.NewGuid().ToString("N")[..6]);

        await using (var context = Factory.CreateDbContext())
        {
            var general = new AdefHelpDeskRoles { PortalId = -1, RoleName = "General" };
            var billing = new AdefHelpDeskRoles { PortalId = -1, RoleName = "Billing" };
            context.AdefHelpDeskRoles.AddRange(general, billing);
            await context.SaveChangesAsync();
            CatchAllRoleId = general.Id;
            BillingRoleId = billing.Id;

            context.AdefHelpDeskUserRoles.Add(new AdefHelpDeskUserRoles { UserId = StaffUser.UserId, RoleId = general.Id });
            context.AdefHelpDeskUserRoles.Add(new AdefHelpDeskUserRoles { UserId = StaffUser.UserId, RoleId = billing.Id });
            await context.SaveChangesAsync();
        }

        var admin = await Actor(Admin);
        Assert.True((await Roles.SaveAsync(admin, CatchAllRoleId, "Everything else.", true, false, true, null)).Ok);
        Assert.True((await Roles.SaveAsync(admin, BillingRoleId, "Invoices, refunds and payments.", false, false, false, null)).Ok);

        await Settings.SetAsync(NextGenSettings.AiProvider, AiOptions.OpenAI);
        await Settings.SetAsync(NextGenSettings.AiModel, "test-model");
        await Settings.SetAsync(NextGenSettings.AiApiKey, "test-key");
        await Settings.SetAsync(NextGenSettings.PublicBaseUrl, "https://helpdesk.example.test");
        await Settings.SetAsync(NextGenSettings.Enabled, enabled ? "True" : "False");
        return this;
    }

    public async Task<HelpDeskActor> Actor(AdefHelpDeskUsers user) =>
        (await Actors.FromUserIdAsync(user.UserId, ActorChannel.Web))!;

    public Task<HelpDeskActor> CustomerActor() => Actor(Customer);

    public async Task<int> AddPageAsync(string path, string title, string markdown, string audience = "Customer", string? origin = null)
    {
        var result = await Kb.SaveAsync(await Actor(Admin), new KbEdit(null, path, title, "", "", audience, null, origin, markdown), null);
        Assert.True(result.Ok, result.Message);
        return result.PageId!.Value;
    }

    public async Task<T> QueryAsync<T>(Func<ADefHelpDeskContext, Task<T>> query)
    {
        await using var context = Factory.CreateDbContext();
        return await query(context);
    }

    public Task<AdefHelpDeskAiTicket> AiTicket(int taskId) =>
        QueryAsync(c => c.AdefHelpDeskAiTicket.AsNoTracking().FirstAsync(x => x.TaskId == taskId));

    public Task<AdefHelpDeskTasks> Ticket(int taskId) =>
        QueryAsync(c => c.AdefHelpDeskTasks.AsNoTracking().FirstAsync(x => x.TaskId == taskId));

    public const string AnswerFromSync =
        """{"answerMarkdown":"Open **Settings**, then **Reset sync**.","answered":true,"sourcePaths":["Sync/Reset-sync"],"suggestedNextStep":null,"isEnglish":true}""";
}
