using ADefHelpDeskApp;
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Data;
using ADefHelpDeskWebApp.Jwt;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using ADefHelpDeskWebApp.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using Radzen;
using System.Text;
using Tewr.Blazor.FileReader;
using Microsoft.Extensions.DependencyInjection;
using ADefHelpDeskWebApp.Components.Account;
using Microsoft.IdentityModel.Tokens;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using Microsoft.AspNetCore.Builder;
using ADefHelpDeskWebApp.Areas.Identity;

namespace ADefHelpDeskWebApp
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            builder.AddServiceDefaults();

            builder.Services.AddRazorPages();
            builder.Services.AddServerSideBlazor();

            // The DefaultConnection connection string is supplied by the Aspire AppHost as an environment variable
            builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
                .AddEnvironmentVariables();

            // Get HostingEnvironment
            var env = builder.Environment;

            builder.Services.AddScoped<IdentityUserAccessor>();
            builder.Services.AddScoped<IdentityRedirectManager>();

            // The factory is for the new services; it also registers the scoped context existing code uses
            builder.Services.AddDbContextFactory<ADefHelpDeskContext>(options =>
            options.UseSqlServer(
                builder.Configuration.GetConnectionString("DefaultConnection")));

            string GoogleClientID = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx";
            string GoogleClientSecret = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx";
            string MicrosoftClientId = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx";
            string MicrosoftClientSecret = "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx";

            try
            {
                GeneralSettings objGeneralSettings = new GeneralSettings(builder.Configuration.GetConnectionString("DefaultConnection"));

                if (objGeneralSettings.GoogleClientID.Trim() != "")
                {
                    GoogleClientID = objGeneralSettings.GoogleClientID.Trim();
                    GoogleClientSecret = objGeneralSettings.GoogleClientSecret.Trim();
                }

                if (objGeneralSettings.MicrosoftClientID.Trim() != "")
                {
                    MicrosoftClientId = objGeneralSettings.MicrosoftClientID.Trim();
                    MicrosoftClientSecret = objGeneralSettings.MicrosoftClientSecret.Trim();
                }
            }
            catch
            {
                // Do nothing
            }

            builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();

            builder.Services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSqlServer(
                    builder.Configuration.GetConnectionString("DefaultConnection")));

            builder.Services.AddDefaultIdentity<ApplicationUser>(options => options.SignIn.RequireConfirmedAccount = false)
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddUserManager<UserManager<ApplicationUser>>() // Ensure UserManager<ApplicationUser> is registered
            .AddSignInManager()
            .AddRoleManager<RoleManager<IdentityRole>>() // Add RoleManager
            .AddDefaultTokenProviders();

            // Wrong passwords lock the account for a while. Existing passwords stay valid whatever their length.
            builder.Services.Configure<IdentityOptions>(options =>
            {
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
                options.Password.RequiredLength = 12;
            });
            SecuritySetup.AddSignInLimits(builder.Services);

            // A sign-in cookie from another database (or from before the tables exist) is not a reason
            // to fail the request: the visitor is simply not signed in.
            builder.Services.ConfigureApplicationCookie(options =>
            {
                var validate = options.Events.OnValidatePrincipal;
                options.Events.OnValidatePrincipal = async context =>
                {
                    try
                    {
                        await validate(context);
                    }
                    catch (Microsoft.Data.SqlClient.SqlException)
                    {
                        context.RejectPrincipal();
                    }
                };
            });

            builder.Services.AddAuthentication()
            .AddJwtBearer(options =>
            {
                options.SaveToken = true;
                options.ClaimsIssuer = "ADefHelpDesk";
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    // Read per request because the key does not exist until the install wizard has run.
                    // The placeholder is public, so it must never be accepted as a signing key.
                    IssuerSigningKeyResolver = (token, securityToken, kid, parameters) =>
                    {
                        string key = ApiSecurityController.GetAPIEncryptionKeyKey(
                            builder.Configuration.GetConnectionString("DefaultConnection"));

                        return string.IsNullOrWhiteSpace(key) || key == ApiSecurityController.MissingEncryptionKey
                            ? Array.Empty<SecurityKey>()
                            : new SecurityKey[] { new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)) };
                    },
                    ValidateIssuer = true,
                    ValidIssuer = TokenService.Issuer,
                    ValidateAudience = true,
                    ValidAudience = TokenService.Audience,
                    ValidateLifetime = true
                };

                // A token stops working as soon as its API account is deactivated or deleted
                options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var factory = context.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<ADefHelpDeskContext>>();
                        await using var db = await factory.CreateDbContextAsync(context.HttpContext.RequestAborted);

                        bool valid = int.TryParse(context.Principal?.FindFirst("Id")?.Value, out int id)
                            && await db.AdefHelpDeskApiSecurity.AnyAsync(x => x.Id == id && x.IsActive, context.HttpContext.RequestAborted);

                        if (!valid)
                        {
                            context.Fail("The API account is not active.");
                        }
                    }
                };
            })
            .AddGoogle(googleoptions =>
            {
                googleoptions.ClientId = GoogleClientID;
                googleoptions.ClientSecret = GoogleClientSecret;
            })
           .AddMicrosoftAccount(microsoftOptions =>
           {
               microsoftOptions.ClientId = MicrosoftClientId;
               microsoftOptions.ClientSecret = MicrosoftClientSecret;
           });

            builder.Services.AddSingleton<IConfiguration>(builder.Configuration);

            // OpenAPI configuration (Microsoft.AspNetCore.OpenApi - replaces Swashbuckle)
            builder.Services.AddControllers();
            builder.Services.AddOpenApi("v1", options =>
            {
                // .NET 11 defaults to OpenAPI 3.2; stay on 3.1 for existing API clients
                options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;

                options.AddDocumentTransformer((document, context, cancellationToken) =>
                {
                    document.Info = new OpenApiInfo
                    {
                        Version = "v1",
                        Title = "External API",
                        Description = "ADefHelpDesk Web API"
                    };
                    return Task.CompletedTask;
                });

                // Bearer/JWT security definition + global requirement
                options.AddDocumentTransformer((document, context, cancellationToken) =>
                {
                    document.Components ??= new OpenApiComponents();
                    document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
                    document.Components.SecuritySchemes["bearerAuth"] = new OpenApiSecurityScheme
                    {
                        Name = "Authorization",
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        BearerFormat = "JWT",
                        In = ParameterLocation.Header,
                        Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\""
                    };

                    document.Security ??= new List<OpenApiSecurityRequirement>();
                    document.Security.Add(new OpenApiSecurityRequirement
                    {
                        {
                            new OpenApiSecuritySchemeReference("bearerAuth", document),
                            new List<string>()
                        }
                    });
                    return Task.CompletedTask;
                });

                // Hide Identity UI "Account/" routes from the document
                options.AddDocumentTransformer<HideAccountEndpointsDocumentTransformer>();
            });

            // Logs live in Azure Table Storage. Writes are queued and never fail a request.
            builder.Services.AddSingleton<ADefHelpDeskWebApp.Logging.ILogStorageSettings, ADefHelpDeskWebApp.Logging.LogStorageSettings>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.Logging.ILogStore, ADefHelpDeskWebApp.Logging.TableLogStore>();
            builder.Services.AddHostedService<ADefHelpDeskWebApp.Logging.LogQueueWorker>();

            // Install and upgrade
            builder.Services.AddSingleton<ADefHelpDeskWebApp.Upgrade.UpgradeGate>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.Upgrade.LogMigrator>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.Upgrade.UpgradeRunner>();

            // Add Caching support
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<AnonymousLimiter>();
            builder.Services.AddHostedService<SecurityCleanup>();

            // ADefHelpDesk Services
            builder.Services.AddHttpClient();
            builder.Services.AddScoped<GeneralSettings>();
            builder.Services.AddScoped<InstallUpdateState>();
            builder.Services.AddScoped<JWTAuthenticationService>();
            builder.Services.AddScoped<TokenService>();
            builder.Services.AddScoped<ApplicationSettingsController>();
            builder.Services.AddScoped<UserManagerController>();
            builder.Services.AddScoped<RegisterController>();
            builder.Services.AddScoped<ProfileController>();
            builder.Services.AddScoped<CategoryTreeController>();
            builder.Services.AddScoped<CategoryNodesController>();
            builder.Services.AddScoped<CategoryController>();
            builder.Services.AddScoped<RoleController>();
            builder.Services.AddScoped<EmailAdminController>();
            builder.Services.AddScoped<SystemLogController>();
            builder.Services.AddScoped<ApiSecurityController>();
            builder.Services.AddScoped<FilesController>();
            builder.Services.AddScoped<DashboardController>();
            builder.Services.AddScoped<TaskController>();
            builder.Services.AddScoped<UploadTaskController>();
            builder.Services.AddScoped<SearchParametersController>();
            builder.Services.AddScoped<LogController>();

            // Next Generation App
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.NextGenSettings>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.NextGenReadiness>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.IActorResolver, ADefHelpDeskWebApp.NextGen.ActorResolver>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.AiRoleService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Ai.IAiClientProvider, ADefHelpDeskWebApp.NextGen.Ai.AiClientProvider>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Knowledge.IKnowledgeStore, ADefHelpDeskWebApp.NextGen.Knowledge.KnowledgeStore>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Ai.AiLogWriter>();
            builder.Services.AddSingleton(_ => new ADefHelpDeskWebApp.NextGen.Ai.AiModelCatalog());
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.NextGenAdminService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.RoleConflictService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Ai.ISupportAgent, ADefHelpDeskWebApp.NextGen.Ai.SupportAgent>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Ai.ITicketRouter, ADefHelpDeskWebApp.NextGen.Ai.TicketRouter>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.TicketLifecycle>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.IConversationService, ADefHelpDeskWebApp.NextGen.ConversationService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Staff.IStaffAssistService, ADefHelpDeskWebApp.NextGen.Staff.StaffAssistService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Staff.InsightsJob>();
            builder.Services.AddHostedService<ADefHelpDeskWebApp.NextGen.NextGenWorker>();

            // Screen help: consent, listed sites, page tools
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.ScreenHelp.PageToolHub>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpService>();
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.ScreenHelp.IScreenHelpService>(sp => sp.GetRequiredService<ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpService>());
            builder.Services.AddSingleton<ADefHelpDeskWebApp.NextGen.Ai.IPageToolSource>(sp => sp.GetRequiredService<ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpService>());
            builder.Services.AddScoped<ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpState>();

            // The visitor's real IP address (recorded with a consent, and used by the sign-in limits) and
            // whether the visitor used https. Forwarded headers are trusted only from the proxies and
            // networks named in configuration.
            builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                    | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;

                foreach (string proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>())
                {
                    if (System.Net.IPAddress.TryParse(proxy, out var address))
                    {
                        options.KnownProxies.Add(address);
                    }
                }

                foreach (string network in builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? Array.Empty<string>())
                {
                    if (System.Net.IPNetwork.TryParse(network, out var parsed))
                    {
                        options.KnownIPNetworks.Add(parsed);
                    }
                }
            });

            // MCP: personal access tokens, two endpoints, rate limit
            ADefHelpDeskWebApp.NextGen.Mcp.McpSetup.AddHelpDeskMcp(builder.Services);

            // Local test accounts: Development environment only, and only while DevTestAccounts:Enabled is true
            if (ADefHelpDeskWebApp.Classes.DevTestAccounts.IsOn(builder.Configuration, builder.Environment))
            {
                builder.Services.AddHostedService<ADefHelpDeskWebApp.Classes.DevTestAccounts>();
            }

            // Radzen Services
            builder.Services.AddScoped<DialogService>();
            builder.Services.AddScoped<NotificationService>();
            builder.Services.AddScoped<TooltipService>();
            builder.Services.AddScoped<ContextMenuService>();

            // Tewr.Blazor.FileReader
            builder.Services.AddFileReaderService();

            var app = builder.Build();

            // For the static methods that cannot take a service
            ADefHelpDeskWebApp.Logging.LogStores.Current = app.Services.GetRequiredService<ADefHelpDeskWebApp.Logging.ILogStore>();
            ADefHelpDeskWebApp.NextGen.NextGenServices.Lifecycle = app.Services.GetRequiredService<ADefHelpDeskWebApp.NextGen.TicketLifecycle>();

            // Configure the HTTP request pipeline.
            // First, so that everything after it sees the visitor's real address and scheme.
            app.UseForwardedHeaders();

            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.UseSecurityHeaders();

            // While an upgrade is pending the database does not match this code:
            // APIs answer 503 until the wizard has finished.
            app.Use(async (context, next) =>
            {
                var path = context.Request.Path;

                if ((path.StartsWithSegments("/api") || path.StartsWithSegments("/mcp") || path.StartsWithSegments("/screen-help"))
                    && !context.RequestServices.GetRequiredService<ADefHelpDeskWebApp.Upgrade.UpgradeGate>().IsReady)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    context.Response.Headers.RetryAfter = "120";
                    await context.Response.WriteAsync("Upgrade in progress. Please try again in a few minutes.");
                    return;
                }

                await next();
            });

            app.UseRouting();
            app.UseHttpsRedirection();
            app.UseAccountPageAllowList();
            app.HideUploadedFiles();
            // .vtt, the captions of the help videos, is not among the file types served by default
            var fileTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
            fileTypes.Mappings[".vtt"] = "text/vtt";
            app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = fileTypes });
            app.UseCookiePolicy();

            // Cross-origin access for /screen-help only, and only for sites listed in the knowledgebase
            ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpEndpoints.UseScreenHelpCors(app);

            // An MCP endpoint that is switched off answers 404, before anyone is asked to sign in
            ADefHelpDeskWebApp.NextGen.Mcp.McpSetup.UseHelpDeskMcpSwitches(app);

            app.UseAuthentication();
            app.UseAuthorization();
            app.UseRateLimiter();

            app.UseAntiforgery();

            app.MapDefaultEndpoints();

            app.MapControllers();

            // The endpoints another listed site's page talks to
            ADefHelpDeskWebApp.NextGen.ScreenHelp.ScreenHelpEndpoints.MapScreenHelp(app);

            // /mcp/customer and /mcp/admin
            ADefHelpDeskWebApp.NextGen.Mcp.McpSetup.MapHelpDeskMcp(app);

            // OpenAPI document at /openapi/v1.json and Scalar UI at /scalar/v1
            app.MapOpenApi();
            app.MapScalarApiReference();

            app.MapBlazorHub();
            app.MapFallbackToPage("/_Host");

            app.Run();
        }
    }
}