using System;
using System.IO;
using System.Linq;
using System.Threading.RateLimiting;
using ADefHelpDeskWebApp.Upgrade;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>The parts of the request pipeline that protect the site.</summary>
    public static class SecuritySetup
    {
        /// <summary>For the sign-in pages and GetAuthToken: 20 attempts a minute per IP address.</summary>
        public const string SignInPolicy = "signin";

        /// <summary>For API methods that check a user's password: 60 a minute per API account, because all users share the integrator's address.</summary>
        public const string ApiSignInPolicy = "signin-api";

        // AddDefaultIdentity brings a complete set of account pages, among them a registration page that
        // ignores this site's settings. Only the pages this application uses are answered.
        private static readonly string[] AccountPages =
        {
            "/Account/Login", "/Account/LogOut", "/Account/ExternalLogin", "/Account/Lockout",
            "/Account/AccessDenied", "/Account/LoginWith2fa", "/Account/LoginWithRecoveryCode",
        };

        public static void AddSignInLimits(this IServiceCollection services)
        {
            services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

                options.AddPolicy(SignInPolicy, context =>
                    // Opening the sign-in page is not an attempt
                    HttpMethods.IsGet(context.Request.Method) && !context.Request.Path.StartsWithSegments("/api")
                        ? RateLimitPartition.GetNoLimiter("page")
                        : PerMinute(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", 20));

                options.AddPolicy(ApiSignInPolicy, context =>
                    PerMinute(context.User.FindFirst("Id")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown", 60));
            });
        }

        private static RateLimitPartition<string> PerMinute(string key, int permits) =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });

        /// <summary>Placed after routing: the endpoint decides, so an unusual spelling of the address makes no difference.</summary>
        public static void UseAccountPageAllowList(this IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                var page = context.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>();

                if (page != null
                    && string.Equals(page.AreaName, "Identity", StringComparison.OrdinalIgnoreCase)
                    && page.ViewEnginePath.StartsWith("/Account/", StringComparison.OrdinalIgnoreCase)
                    && !AccountPages.Contains(page.ViewEnginePath, StringComparer.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await next();
            });
        }

        public static void UseSecurityHeaders(this IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                var headers = context.Response.Headers;
                headers["X-Content-Type-Options"] = "nosniff";
                // A ticket link holds the ticket password: other sites must not see the full address
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
                headers["X-Frame-Options"] = "SAMEORIGIN";

                // Enforced: the rules that cannot affect a page of this application
                headers["Content-Security-Policy"] = "object-src 'none'; base-uri 'self'; frame-ancestors 'self'";

                // Reported only: some components still use inline event handlers. When the browser
                // console stays empty on every page, move these rules to the header above.
                headers["Content-Security-Policy-Report-Only"] =
                    "default-src 'self'; "
                    + "script-src 'self' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com; "
                    + "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://fonts.googleapis.com; "
                    + "font-src 'self' https://fonts.gstatic.com https://cdnjs.cloudflare.com data:; "
                    + "img-src 'self' data: https:; "
                    + "connect-src 'self' ws: wss:; "
                    + "frame-src 'self' https://www.youtube-nocookie.com";

                await next();
            });
        }

        /// <summary>Uploaded files are given out by the application only, after its checks. Older sites keep them in wwwroot\Files.</summary>
        public static void HideUploadedFiles(this WebApplication app)
        {
            if (!string.IsNullOrEmpty(app.Environment.WebRootPath))
            {
                app.Environment.WebRootFileProvider = new WebRootWithoutUploads(
                    app.Environment.WebRootFileProvider, Path.Combine(app.Environment.WebRootPath, "Files"));
            }

            app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments("/Files"))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await next();
            });
        }
    }

    /// <summary>
    /// The web root without the upload folder. It compares the real path of the file, so
    /// "//Files/x" or "/css/..%5CFiles/x" are refused as well.
    /// </summary>
    public sealed class WebRootWithoutUploads : IFileProvider
    {
        private readonly IFileProvider _inner;
        private readonly string _uploads;

        public WebRootWithoutUploads(IFileProvider inner, string uploads)
        {
            _inner = inner;
            _uploads = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploads));
        }

        private bool IsUpload(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string full = Path.GetFullPath(path);
            return full.Equals(_uploads, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(_uploads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        public IFileInfo GetFileInfo(string subpath)
        {
            var file = _inner.GetFileInfo(subpath);
            return IsUpload(file.PhysicalPath) ? new NotFoundFileInfo(file.Name) : file;
        }

        public IDirectoryContents GetDirectoryContents(string subpath)
        {
            var contents = _inner.GetDirectoryContents(subpath);
            return contents.Exists && contents.Any(x => IsUpload(x.PhysicalPath)) && subpath.Trim('/', '\\').Length > 0
                ? NotFoundDirectoryContents.Singleton
                : contents;
        }

        public IChangeToken Watch(string filter) => _inner.Watch(filter);
    }

    /// <summary>
    /// Runs once after start, when the database is up to date. Earlier versions kept an MD5 hash of
    /// the current password in ADefHelpDesk_Users, and could hold logins that never lock. Both
    /// statements change nothing on a database that is already clean. They also kept attachments in
    /// a public Azure Storage container; a site that was upgraded before the upgrade itself closed
    /// that container gets it closed here.
    /// </summary>
    public sealed class SecurityCleanup : BackgroundService
    {
        private readonly IDbContextFactory<ADefHelpDeskContext> _db;
        private readonly UpgradeGate _gate;
        private readonly ILogger<SecurityCleanup> _logger;

        public SecurityCleanup(IDbContextFactory<ADefHelpDeskContext> db, UpgradeGate gate, ILogger<SecurityCleanup> logger)
        {
            _db = db;
            _gate = gate;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            bool databaseDone = false;
            TimeSpan wait = TimeSpan.FromSeconds(30);

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    if (_gate.IsReady)
                    {
                        databaseDone = databaseDone || await TryRunAsync(stoppingToken);

                        if (databaseDone)
                        {
                            if (await TrySecureAttachmentsAsync(stoppingToken))
                            {
                                return;
                            }

                            // Storage that cannot be reached is tried less and less often, at least once an hour
                            wait = TimeSpan.FromSeconds(Math.Min(3600, wait.TotalSeconds * 2));
                        }
                    }

                    await Task.Delay(wait, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                // The site is stopping
            }
        }

        private async Task<bool> TryRunAsync(CancellationToken ct)
        {
            try
            {
                await RunOnceAsync(_db, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "The clean-up of old password hashes failed. It will be tried again.");
                return false;
            }
        }

        private async Task<bool> TrySecureAttachmentsAsync(CancellationToken ct)
        {
            string connection = "";

            try
            {
                await using (var context = await _db.CreateDbContextAsync(ct))
                {
                    connection = context.Database.GetConnectionString() ?? "";
                }

                await FileUtility.MakeFilesContainerPrivateAsync(connection, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string message = $"The attachment container {FileUtility.FilesContainerName} could not be made private, so files in it may be readable by anyone. It will be tried again.";
                _logger.LogError(ex, "{Message}", message);

                // Administrators read the system log, not the server's
                Log.InsertSystemLog(connection, "Security", "", message + " " + ex.GetBaseException().Message);
                return false;
            }
        }

        public static async Task RunOnceAsync(IDbContextFactory<ADefHelpDeskContext> db, CancellationToken ct = default)
        {
            await using var context = await db.CreateDbContextAsync(ct);

            // Users who have not migrated yet keep the old hash: they need it to sign in the first time
            await context.Database.ExecuteSqlRawAsync(
                @"UPDATE u SET u.Password = N''
                  FROM ADefHelpDesk_Users u
                  INNER JOIN AspNetUsers a ON a.NormalizedUserName = UPPER(u.Username)
                  WHERE a.PasswordHash IS NOT NULL AND u.Password <> N''", ct);

            await context.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET LockoutEnabled = 1 WHERE LockoutEnabled = 0", ct);
        }
    }
}
