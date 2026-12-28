using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.Upgrade;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ADefHelpDeskWebApp.Tests;

/// <summary>One group per finding of Docs/SecurityReview.md that was fixed.</summary>
[Collection("sql")]
public class SecurityReviewTests(SqlServerFixture sql)
{
    private const string Password = "Probe#Pass1234";
    private const string ApiPassword = "Api#Password-12345";

    private WebApplicationFactory<Program> Site(string db, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("ConnectionStrings:DefaultConnection", db);
            b.UseSetting("ConnectionStrings:LogTables", sql.StorageConnection);
            b.UseSetting("LogTablePrefix", "S" + Guid.NewGuid().ToString("N")[..10]);
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

    private static HttpClient Browser(WebApplicationFactory<Program> site, string scheme = "https") =>
        site.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri(scheme + "://localhost") });

    private static async Task Exec(string db, string query)
    {
        await using var conn = new SqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(query, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(string db, string query)
    {
        await using var conn = new SqlConnection(db);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(query, conn);
        return Convert.ToString(await cmd.ExecuteScalarAsync())!;
    }

    private static Task SetAsync(string db, string name, string value) =>
        Exec(db, $"DELETE FROM ADefHelpDesk_Settings WHERE SettingName='{name}'; INSERT INTO ADefHelpDesk_Settings(PortalID,SettingName,SettingValue) VALUES(-1,'{name}',N'{value}')");

    private static async Task AddLogin(WebApplicationFactory<Program> site, string name)
    {
        using var scope = site.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name + "@example.test" }, Password);
        Assert.True(result.Succeeded, string.Join(" ", result.Errors.Select(x => x.Description)));
    }

    private static async Task<bool> PasswordWorks(WebApplicationFactory<Program> site, string name, string password)
    {
        using var scope = site.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await users.CheckPasswordAsync((await users.FindByNameAsync(name))!, password);
    }

    private static string AntiforgeryToken(string html) => Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    private static async Task<(HttpStatusCode Status, string Location, string Html)> Login(HttpClient client, string name, string password, string? code = null)
    {
        string token = AntiforgeryToken(await client.GetStringAsync("/Identity/Account/Login"));
        var form = new Dictionary<string, string>
        {
            ["Input.Email"] = name, ["Input.Password"] = password, ["Input.RememberMe"] = "false", ["__RequestVerificationToken"] = token,
        };
        if (code != null)
        {
            form["Input.VerificationCode"] = code;
        }
        var response = await client.PostAsync("/Identity/Account/Login", new FormUrlEncodedContent(form));
        return (response.StatusCode, response.Headers.Location?.ToString() ?? "", await response.Content.ReadAsStringAsync());
    }

    private static int AddApiAccount(string db, string stored, params string[] permissions)
    {
        using var context = SqlServerFixture.Context(db);
        var account = new AdefHelpDeskApiSecurity
        {
            Username = "api", Password = stored, ContactName = "", ContactCompany = "", ContactWebsite = "", ContactEmail = "", ContactPhone = "", IsActive = true,
        };
        context.AdefHelpDeskApiSecurity.Add(account);
        context.SaveChanges();
        foreach (string permission in permissions)
        {
            context.AdefHelpDeskApiSecurityPermission.Add(new AdefHelpDeskApiSecurityPermission { ApiSecurityUser = account.Id, PermissionName = permission, IsEnabled = true });
        }
        context.SaveChanges();
        return account.Id;
    }

    private static async Task<object> Credentials(string db, string password = ApiPassword, string? guid = null) => new
    {
        userName = "api", password, applicationGUID = guid ?? await Scalar(db, "SELECT SettingValue FROM ADefHelpDesk_Settings WHERE SettingName='ApplicationGUID'"),
    };

    private static async Task<HttpClient> ApiClient(WebApplicationFactory<Program> site, string db)
    {
        var client = Browser(site);
        var response = await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await response.Content.ReadAsStringAsync()).Trim('"'));
        return client;
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] values) => new(values.Select(x => KeyValuePair.Create(x.Key, x.Value)));

    private static FormUrlEncodedContent Search() => Form(("searchString", "example"), ("rowsPerPage", "10"), ("pageNumber", "0"));

    /// <summary>A refused API call throws inside the test server (it becomes 403 or 500 on a real one).</summary>
    private static async Task<bool> Allowed(Func<Task<HttpResponseMessage>> call)
    {
        try
        {
            return (await call()).IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex.GetBaseException().Message.Contains("is not allowed"))
        {
            return false;
        }
    }

    /// <summary>The log rows of the types, once the background writer has saved at least the number asked for.</summary>
    private static async Task<List<SystemLogRow>> LogRows(WebApplicationFactory<Program> site, int atLeast, params string[] types)
    {
        var store = site.Services.GetRequiredService<ILogStore>();
        var rows = new List<SystemLogRow>();
        for (int i = 0; i < 40; i++)
        {
            rows.Clear();
            foreach (string type in types)
            {
                rows.AddRange((await store.ReadSystemAsync(new SystemLogQuery(null, null, type, null, 200), null)).Rows);
            }
            if (rows.Count >= atLeast)
            {
                break;
            }
            await Task.Delay(250);
        }
        return rows;
    }

    // ---- SEC-001, 015, 016, 017, 012: pages and headers

    [Fact]
    public async Task Pages_redirects_and_headers()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        await using var site = Site(db, ("https_port", "443"));
        var client = Browser(site);

        foreach (string page in new[] { "Register", "register", "register/", "ForgotPassword", "ResetPassword?code=x", "ResendEmailConfirmation", "ConfirmEmail", "RegisterConfirmation?email=x" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Identity/Account/" + page)).StatusCode);
        }
        foreach (string page in new[] { "Login", "Lockout", "AccessDenied" })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Identity/Account/" + page)).StatusCode);
        }

        // The host name of the caller is never used for the redirect
        var refresh = new HttpRequestMessage(HttpMethod.Get, "/api/Refresh");
        refresh.Headers.Host = "evil.example";
        Assert.Equal("/", (await client.SendAsync(refresh)).Headers.Location!.ToString());

        // HTTP is redirected. A header from an unknown proxy does not change that.
        var http = Browser(site, "http");
        var redirect = await http.GetAsync("/Identity/Account/Login");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirect.StatusCode);
        Assert.StartsWith("https://localhost/Identity", redirect.Headers.Location!.ToString());

        foreach (string path in new[] { "/", "/css/nextgen.css", "/Identity/Account/Login" })
        {
            var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("SAMEORIGIN", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.Contains("frame-ancestors 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.True(response.Headers.Contains("Content-Security-Policy-Report-Only"));
            Assert.True(response.Headers.Contains("Referrer-Policy"));
        }
    }

    [Fact]
    public async Task Uploaded_files_are_not_static_files()
    {
        string root = Directory.CreateTempSubdirectory("adhd-web-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Files"));
            Directory.CreateDirectory(Path.Combine(root, "css"));
            await File.WriteAllTextAsync(Path.Combine(root, "Files", "a.txt"), "upload");
            await File.WriteAllTextAsync(Path.Combine(root, "css", "a.txt"), "style");
            using var inner = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(root);
            var provider = new WebRootWithoutUploads(inner, Path.Combine(root, "Files"));

            Assert.True(provider.GetFileInfo("/css/a.txt").Exists);
            foreach (string path in new[] { "/Files/a.txt", "/files/A.TXT", "//Files/a.txt", "/css/../Files/a.txt", "/Files\\a.txt" })
            {
                Assert.False(provider.GetFileInfo(path).Exists, path);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }

        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        await using var site = Site(db);
        Assert.Equal(HttpStatusCode.NotFound, (await Browser(site).GetAsync("/Files/a.txt")).StatusCode);
        Assert.False(Utility.ValidateFileExtension(".html"));
        Assert.False(Utility.ValidateFileExtension(".HTM"));
        Assert.True(Utility.ValidateFileExtension(".pdf"));
        Assert.DoesNotContain("wwwroot", ADefHelpDeskWebApp.Controllers.ApplicationSettingsController.DefaultFilesPath(new FakeEnvironment()));
    }

    // ---- SEC-004: a database error never opens the install wizard

    [Fact]
    public async Task A_database_error_is_not_a_first_install()
    {
        string db = await sql.CreateDatabaseAsync();
        await using var site = Site(db);
        var client = Browser(site);
        _ = await client.GetAsync("/health");
        Assert.Contains("Create Administrator", await client.GetStringAsync("/"));

        TestData.AddUser(db, "admin", true);
        Assert.DoesNotContain("Create Administrator", await client.GetStringAsync("/"));

        // The question "is there an administrator" now fails
        await Exec(db, "EXEC sp_rename 'ADefHelpDesk_Users.IsSuperUser', 'IsSuperUser2', 'COLUMN'");
        string html = await client.GetStringAsync("/");
        Assert.DoesNotContain("Create Administrator", html);
        Assert.Contains("Try Again", html);

        Assert.Equal("00.00.00", UpgradeGate.DatabaseVersion(""));
        Assert.ThrowsAny<SqlException>(() => UpgradeGate.DatabaseVersion("Server=127.0.0.1,9;Database=x;User ID=x;Password=x;Connect Timeout=1;TrustServerCertificate=True"));
    }

    // ---- SEC-005, 006, 020: sign-in

    [Fact]
    public async Task Wrong_passwords_lock_the_account_and_are_logged()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        TestData.AddUser(db, "low");
        await using var site = Site(db);
        _ = site.Services;
        await AddLogin(site, "low");
        var client = Browser(site);

        for (int i = 0; i < 5; i++)
        {
            await Login(client, "low", "wrong");
        }

        Assert.Contains("Lockout", (await Login(client, "low", Password)).Location);

        // A name with a line break stays one line
        await Login(client, "low\r\nforged entry", "wrong");
        Assert.Equal("low  forged entry", SecurityLog.Clean("low\r\nforged entry", 256));

        // 7 attempts were made. From the 21st in a minute the address is refused.
        for (int i = 0; i < 13; i++)
        {
            await Login(client, "nobody", "wrong");
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "nobody", "wrong")).Status);

        var log = await LogRows(site, 20, SecurityLog.LoginFailed, SecurityLog.LoginLockedOut);
        Assert.Equal(20, log.Count);
        Assert.Contains(log, x => x.LogType == SecurityLog.LoginLockedOut && x.UserName == "low");
        Assert.Contains(log, x => x.UserName == "low  forged entry");
        Assert.DoesNotContain(log, x => x.Message.Contains(Password) || x.Message.Contains('\n'));

        await Exec(db, "UPDATE AspNetUsers SET LockoutEnd=NULL, AccessFailedCount=0");
        Assert.True(await PasswordWorks(site, "low", Password));

        using var scope = site.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.False((await users.CreateAsync(new ApplicationUser { UserName = "short", Email = "s@example.test" }, "Short#Pass1")).Succeeded);
    }

    [Fact]
    public async Task Sign_in_accepts_the_username_or_an_unshared_email()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        await using var site = Site(db);
        _ = site.Services;
        await AddLogin(site, "low");
        await AddLogin(site, "other");

        Assert.Equal(HttpStatusCode.Redirect, (await Login(Browser(site), "low", Password)).Status);
        Assert.Equal(HttpStatusCode.Redirect, (await Login(Browser(site), "LOW@example.test", Password)).Status);

        // Wrong passwords count against the account when the email is used as well
        Assert.Equal(HttpStatusCode.OK, (await Login(Browser(site), "low@example.test", "wrong")).Status);
        Assert.Equal("1", await Scalar(db, "SELECT AccessFailedCount FROM AspNetUsers WHERE UserName='low'"));

        // A username wins over the same text as another account's email
        await Exec(db, "UPDATE AspNetUsers SET UserName='low@example.test', NormalizedUserName='LOW@EXAMPLE.TEST' WHERE UserName='other'");
        Assert.Equal(HttpStatusCode.Redirect, (await Login(Browser(site), "low@example.test", Password)).Status);
        Assert.Equal("1", await Scalar(db, "SELECT AccessFailedCount FROM AspNetUsers WHERE UserName='low'"));

        // A shared email is refused, the username still works
        await Exec(db, "UPDATE AspNetUsers SET Email='shared@example.test', NormalizedEmail='SHARED@EXAMPLE.TEST'");
        Assert.Equal(HttpStatusCode.OK, (await Login(Browser(site), "shared@example.test", Password)).Status);
        Assert.Equal(HttpStatusCode.Redirect, (await Login(Browser(site), "low", Password)).Status);
    }

    [Fact]
    public async Task Verified_registration_needs_the_code_once()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        TestData.AddUser(db, "newuser");
        await SetAsync(db, "VerifiedRegistration", "True");
        await Exec(db, "UPDATE ADefHelpDesk_Users SET VerificationCode='ABCDE' WHERE Username='newuser'");
        await using var site = Site(db);
        _ = site.Services;
        await AddLogin(site, "newuser");
        var client = Browser(site);

        // Without the password nobody learns that a code is needed
        Assert.DoesNotContain("Input.VerificationCode", (await Login(client, "newuser", "wrong")).Html);

        var asked = await Login(client, "newuser", Password);
        Assert.Equal(HttpStatusCode.OK, asked.Status);
        Assert.Contains("Input.VerificationCode", asked.Html);
        Assert.Contains("Input.VerificationCode", (await Login(client, "newuser@example.test", Password)).Html);
        Assert.Equal(HttpStatusCode.OK, (await Login(client, "newuser", Password, "WRONG")).Status);
        Assert.Equal("ABCDE", await Scalar(db, "SELECT VerificationCode FROM ADefHelpDesk_Users WHERE Username='newuser'"));

        Assert.Equal(HttpStatusCode.Redirect, (await Login(client, "newuser", Password, "ABCDE")).Status);
        Assert.Equal("", await Scalar(db, "SELECT VerificationCode FROM ADefHelpDesk_Users WHERE Username='newuser'"));
        Assert.Equal(HttpStatusCode.Redirect, (await Login(Browser(site), "newuser", Password)).Status);
    }

    // ---- SEC-002, 009, 010: the external API

    [Fact]
    public async Task Api_cannot_take_over_accounts_or_read_hashes()
    {
        string db = await sql.CreateDatabaseAsync();
        var admin = TestData.AddUser(db, "admin", true);
        var low = TestData.AddUser(db, "low");
        await Exec(db, "UPDATE ADefHelpDesk_Users SET VerificationCode='SECRETCODE', Password='SECRETHASH', RIAPassword='SECRETRIA' WHERE Username='low'");
        await Exec(db, "INSERT INTO ADefHelpDesk_Roles(PortalID,RoleName) VALUES(-1,'Team')");
        string role = await Scalar(db, "SELECT MAX(ID) FROM ADefHelpDesk_Roles");
        await using var site = Site(db);
        _ = site.Services;
        await AddLogin(site, "admin");
        await AddLogin(site, "low");
        int account = AddApiAccount(db, ApiPassword, "UpdateUser", "SearchUsers", "GetUser", "CreateUser");
        var api = await ApiClient(site, db);

        string found = await (await api.PostAsync("/api/V1/SearchUsers", Search())).Content.ReadAsStringAsync();
        Assert.Contains("low@example.test", found);
        Assert.DoesNotContain("SECRET", found);

        // The id of one user with the name of another
        (string, string)[] attack(int id, string name) => new[]
        {
            ("userId", id.ToString()), ("userName", name), ("firstName", "a"), ("lastName", "b"), ("email", "new" + id + "@example.test"),
            ("password", "Attacker#12345"), ("isSuperUser", "true"), ("userRoles[0].iD", role),
        };
        await api.PostAsync("/api/V1/UpdateUser", Form(attack(low.UserId, "admin")));
        Assert.False(await PasswordWorks(site, "admin", "Attacker#12345"));
        Assert.True(await PasswordWorks(site, "admin", Password));
        Assert.True(await PasswordWorks(site, "low", "Attacker#12345"));
        Assert.Equal("False", await Scalar(db, "SELECT IsSuperUser FROM ADefHelpDesk_Users WHERE Username='low'"));
        Assert.Equal("0", await Scalar(db, "SELECT COUNT(*) FROM ADefHelpDesk_UserRoles"));

        await api.PostAsync("/api/V1/UpdateUser", Form(attack(admin.UserId, "admin")));
        Assert.True(await PasswordWorks(site, "admin", Password));
        Assert.Equal("admin@example.test", await Scalar(db, "SELECT Email FROM ADefHelpDesk_Users WHERE Username='admin'"));

        var log = await LogRows(site, 2, SecurityLog.UserChanged, SecurityLog.PasswordChanged);
        Assert.Contains(log, x => x.LogType == SecurityLog.UserChanged && x.UserName == "api" && x.Message.Contains("low"));
        Assert.Contains(log, x => x.LogType == SecurityLog.PasswordChanged && x.Message.Contains("low"));
        Assert.DoesNotContain(log, x => x.Message.Contains("Attacker"));

        // A permission that is taken away stops working at once, and so does an account
        Assert.True(await Allowed(() => api.PostAsync("/api/V1/SearchUsers", Search())));
        await Exec(db, "UPDATE ADefHelpDesk_ApiSecurityPermission SET IsEnabled=0 WHERE PermissionName='SearchUsers'");
        Assert.False(await Allowed(() => api.PostAsync("/api/V1/SearchUsers", Search())));
        await Exec(db, $"UPDATE ADefHelpDesk_ApiSecurityPermission SET IsEnabled=1; UPDATE ADefHelpDesk_ApiSecurity SET IsActive=0 WHERE ID={account}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.PostAsync("/api/V1/SearchUsers", Search())).StatusCode);

        // The token names its issuer and audience and lasts one hour
        string payload = api.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '='))).RootElement;
        Assert.Equal("ADefHelpDesk", claims.GetProperty("iss").GetString());
        Assert.Equal("ADefHelpDesk.Api", claims.GetProperty("aud").GetString());
        Assert.InRange(claims.GetProperty("exp").GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 3400, 3600);
    }

    // ---- SEC-007, 008: API passwords and tokens

    [Fact]
    public async Task Api_passwords_are_hashed_and_sent_in_the_body()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        int id = AddApiAccount(db, ApiPassword);
        string stored() => Scalar(db, "SELECT Password FROM ADefHelpDesk_ApiSecurity").Result;

        await using (var site = Site(db))
        {
            var client = Browser(site);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db, ApiPassword.ToLowerInvariant()))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db, ApiPassword, "other"))).StatusCode);
            Assert.Equal(ApiPassword, stored());
            Assert.Equal(2, (await LogRows(site, 2, SecurityLog.ApiLoginFailed)).Count);

            // The first use replaces the old plain password with a hash
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db))).StatusCode);
            string hash = stored();
            Assert.StartsWith("v1:", hash);
            Assert.DoesNotContain(ApiPassword, hash);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/V1/GetAuthToken", await Credentials(db, hash))).StatusCode);

            using var scope = site.Services.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<ApiSecurityController>();
            var shown = accounts.Get("admin").Single(x => x.id == id);
            Assert.Equal("", shown.password);

            // Saving without a password keeps it; a short one is refused
            Assert.True(accounts.Put(id, shown, "admin").Success);
            Assert.Equal(hash, stored());
            shown.password = "short";
            Assert.False(accounts.Put(id, shown, "admin").Success);
            Assert.Equal(hash, stored());
        }

        await using var closed = Site(db, ("ExternalApi:AllowGetAuthToken", "false"));
        Assert.Equal(HttpStatusCode.Gone, (await Browser(closed).GetAsync("/api/V1/GetAuthToken?UserName=api&Password=x&ApplicationGUID=x")).StatusCode);
    }

    // ---- SEC-011: old hashes

    [Fact]
    public async Task Old_hashes_of_migrated_users_are_removed()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        TestData.AddUser(db, "waiting");
        await Exec(db, "UPDATE ADefHelpDesk_Users SET Password='OLDHASH'");
        await using var site = Site(db);
        _ = site.Services;
        await AddLogin(site, "Admin");
        await Exec(db, "UPDATE AspNetUsers SET LockoutEnabled=0");

        await SecurityCleanup.RunOnceAsync(site.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<ADefHelpDeskContext>>());

        Assert.Equal("", await Scalar(db, "SELECT Password FROM ADefHelpDesk_Users WHERE Username='admin'"));
        Assert.Equal("OLDHASH", await Scalar(db, "SELECT Password FROM ADefHelpDesk_Users WHERE Username='waiting'"));
        Assert.Equal("1", await Scalar(db, "SELECT COUNT(*) FROM AspNetUsers WHERE LockoutEnabled=1"));
    }

    // ---- SEC-013, 014, 015: uploads and email

    [Fact]
    public async Task Uploads_stop_at_the_limit()
    {
        Assert.Equal(1000, (await UploadReader.ReadLimitedAsync(new MemoryStream(new byte[1000]), 1000)).Length);
        var endless = new CountingStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() => UploadReader.ReadLimitedAsync(endless, 200_000));
        Assert.InRange(endless.Sent, 200_000, 400_000);
    }

    private sealed class CountingStream : MemoryStream
    {
        public long Sent;
        public override bool CanRead => true;
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Sent += count; return Task.FromResult(count); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { Sent += buffer.Length; return ValueTask.FromResult(buffer.Length); }
    }

    [Fact]
    public void Visitors_can_create_five_tickets_an_hour()
    {
        AnonymousLimiter create() => new(new MemoryCache(new MemoryCacheOptions()), new ConfigurationBuilder().Build());
        var limiter = create();
        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryTicket("10.0.0.1", $"a{i}@example.test"));
        }
        Assert.False(limiter.TryTicket("10.0.0.1", "new@example.test"));
        Assert.True(limiter.TryTicket("10.0.0.2", "new@example.test"));
        limiter.UndoTicket("10.0.0.1", "a0@example.test");
        Assert.True(limiter.TryTicket("10.0.0.1", "new@example.test"));

        // The same recipient from many addresses
        limiter = create();
        for (int i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryTicket("10.0.0." + i, "Victim@example.test"));
        }
        Assert.False(limiter.TryTicket("10.0.1.1", " victim@example.test"));
    }

    [Fact]
    public async Task Emails_encode_ticket_text_and_link_to_the_configured_site()
    {
        string db = await sql.CreateDatabaseAsync();
        TestData.AddUser(db, "admin", true);
        var customer = TestData.AddUser(db, "customer");
        await SetAsync(db, "NextGen:PublicBaseUrl", "https://help.example.test");
        const string Title = "<a href=\"https://example.test\">Click</a> [objTask.ticketPassword]";
        var sent = new List<(string To, string Subject, string Body)>();
        Email.TestSink = (to, subject, body) => { lock (sent) { sent.Add((to, subject, body)); } };

        try
        {
            var upload = new UploadTaskController(TestHost.Config(db), new FakeEnvironment(), new HttpContextAccessor());
            DTOTask ticket(int? userId) => new()
            {
                description = Title, status = "New", priority = "Normal", requesterUserId = userId, requesterName = "<b>Name</b>", requesterEmail = "victim@example.test",
                requesterPhone = "", assignedRoleId = -1, dueDate = "", estimatedStart = "", estimatedCompletion = "", sendEmails = true,
                selectedTreeNodes = new List<int>(), colDTOTaskDetail = new List<DTOTaskDetail> { new() { description = Title, startTime = "", stopTime = "", userId = -1 } },
            };

            // Not signed in: nothing the visitor wrote goes to the address the visitor entered
            var saved = upload.CreateTaskMethod(db, "https://evil.example/", TestPaths.ContentRoot, ticket(null), null!, "[Unauthenticated]", -1, false, false, false);
            Assert.True(saved.Success, saved.StatusMessage);
            string mail = sent.Single(x => x.To == "victim@example.test").Body;
            Assert.DoesNotContain("Click", mail);
            Assert.DoesNotContain("Name", mail);
            Assert.Contains("https://help.example.test/", mail);
            Assert.DoesNotContain("evil", mail);

            // The administrator sees the text, not a link
            mail = sent.Single(x => x.To == "admin@example.test").Body;
            Assert.Contains("&lt;a href=", mail);
            Assert.DoesNotContain("<a href=\"https://example.test\"", mail);
            Assert.DoesNotContain("evil", mail);

            // Signed in: the requester gets the encoded title
            sent.Clear();
            saved = upload.CreateTaskMethod(db, "https://evil.example/", TestPaths.ContentRoot, ticket(customer.UserId), null!, "customer", customer.UserId, false, false, true);
            Assert.True(saved.Success, saved.StatusMessage);
            mail = sent.Single(x => x.To == "customer@example.test").Body;
            Assert.Contains("&lt;a href=", mail);
            Assert.Contains("&#91;objTask.ticketPassword]", mail);
        }
        finally
        {
            Email.TestSink = null!;
        }
    }
}
