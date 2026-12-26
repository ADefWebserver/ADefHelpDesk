#nullable enable
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.ScreenHelp
{
    /// <summary>
    /// The four endpoints a listed site's page talks to (through screen-help-client.js):
    /// connect with a single-use code, ask for the next command, send a result, stop.
    /// Cross-origin access is allowed for listed origins only, without cookies. A site's
    /// token reaches only its own session's commands, never the chat or tickets.
    /// </summary>
    public static class ScreenHelpEndpoints
    {
        public const string Path = "/screen-help";
        private static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(20);

        private sealed record ConnectRequest(string? Code);
        private sealed record ResultRequest(long CommandId, JsonElement Result);

        /// <summary>Cross-origin rule for /screen-help only: the Origin must be a listed site. No credentials.</summary>
        public static void UseScreenHelpCors(this IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                if (!context.Request.Path.StartsWithSegments(Path))
                {
                    await next();
                    return;
                }

                string origin = context.Request.Headers.Origin.ToString();

                if (origin.Length > 0)
                {
                    var sites = await context.RequestServices.GetRequiredService<IScreenHelpService>().ListSitesAsync(context.RequestAborted);

                    if (sites.Any(x => string.Equals(x.Origin, origin, StringComparison.OrdinalIgnoreCase)))
                    {
                        context.Response.Headers.AccessControlAllowOrigin = origin;
                        context.Response.Headers.Vary = "Origin";
                        context.Response.Headers.AccessControlAllowHeaders = "authorization, content-type";
                        context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                        context.Response.Headers.AccessControlMaxAge = "600";
                    }
                }

                if (HttpMethods.IsOptions(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                await next();
            });
        }

        /// <summary>The session a bearer token belongs to, if it is running and its site is still listed.</summary>
        private static async Task<AdefHelpDeskAiScreenSession?> SessionAsync(HttpContext http, IDbContextFactory<ADefHelpDeskContext> db, IScreenHelpService screenHelp, CancellationToken ct)
        {
            string header = http.Request.Headers.Authorization.ToString();

            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            byte[] hash = ScreenHelpService.Hash(header.Substring(7).Trim());
            await using var context = await db.CreateDbContextAsync(ct);
            var session = await context.AdefHelpDeskAiScreenSession.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash && x.EndedUtc == null, ct);

            if (session == null)
            {
                return null;
            }

            // The request must come from the session's own site
            string origin = http.Request.Headers.Origin.ToString();
            if (origin.Length > 0 && !string.Equals(origin, session.SiteOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Expired, or the site was taken off its page: the session ends now
            bool listed = (await screenHelp.ListSitesAsync(ct)).Any(x => string.Equals(x.Origin, session.SiteOrigin, StringComparison.OrdinalIgnoreCase));

            if (session.UntilUtc <= DateTime.UtcNow || !listed)
            {
                await ScreenHelpService.EndSessionAsync(context, session.SessionId, ct);
                return null;
            }

            return session;
        }

        public static void MapScreenHelp(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup(Path).DisableAntiforgery();

            // POST /screen-help/connect { "code": "<code>" } -> { token, untilUtc, aiName }, or 403
            group.MapPost("/connect", async (HttpContext http, IDbContextFactory<ADefHelpDeskContext> db, IScreenHelpService screenHelp, NextGenSettings settings, CancellationToken ct) =>
            {
                ConnectRequest? body;
                try
                {
                    body = await http.Request.ReadFromJsonAsync<ConnectRequest>(ct);
                }
                catch (JsonException)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                string origin = http.Request.Headers.Origin.ToString();

                if (string.IsNullOrWhiteSpace(body?.Code) || origin.Length == 0)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                byte[] codeHash = ScreenHelpService.Hash(body.Code.Trim());
                string token = ScreenHelpService.NewSecret();
                DateTime now = DateTime.UtcNow;

                await using var context = await db.CreateDbContextAsync(ct);

                // One conditional update: the code works once, before it expires, and only from the session's own site
                int rows = await context.Database.ExecuteSqlRawAsync(
                    @"UPDATE ADefHelpDesk_AiScreenSession SET TokenHash = {0}, CodeHash = NULL, CodeExpiresUtc = NULL
                      WHERE CodeHash = {1} AND CodeExpiresUtc > {2} AND EndedUtc IS NULL AND UntilUtc > {2} AND TokenHash IS NULL AND SiteOrigin = {3}",
                    new object[] { ScreenHelpService.Hash(token), codeHash, now, origin.ToLowerInvariant() }, ct);

                if (rows != 1)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                var session = await context.AdefHelpDeskAiScreenSession.AsNoTracking().FirstAsync(x => x.TokenHash == ScreenHelpService.Hash(token), ct);

                // The site must still be listed
                if (!(await screenHelp.ListSitesAsync(ct)).Any(x => string.Equals(x.Origin, session.SiteOrigin, StringComparison.OrdinalIgnoreCase)))
                {
                    await ScreenHelpService.EndSessionAsync(context, session.SessionId, ct);
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                return Results.Json(new { token, untilUtc = session.UntilUtc, aiName = (await settings.GetAsync(ct)).AiName });
            });

            // GET /screen-help/next -> { commandId, tool, arguments }, 204 when idle, 403 when ended
            group.MapGet("/next", async (HttpContext http, IDbContextFactory<ADefHelpDeskContext> db, IScreenHelpService screenHelp, CancellationToken ct) =>
            {
                DateTime giveUp = DateTime.UtcNow.Add(LongPoll);

                while (true)
                {
                    var session = await SessionAsync(http, db, screenHelp, ct);

                    if (session == null)
                    {
                        return Results.StatusCode(StatusCodes.Status403Forbidden);
                    }

                    await using (var context = await db.CreateDbContextAsync(ct))
                    {
                        var command = await context.AdefHelpDeskAiScreenCommand.AsNoTracking()
                            .Where(x => x.SessionId == session.SessionId && x.CompletedUtc == null)
                            .OrderBy(x => x.CommandId).FirstOrDefaultAsync(ct);

                        if (command != null)
                        {
                            JsonElement arguments;
                            try
                            {
                                arguments = JsonDocument.Parse(command.ArgumentsJson).RootElement.Clone();
                            }
                            catch (JsonException)
                            {
                                arguments = JsonDocument.Parse("{}").RootElement.Clone();
                            }

                            return Results.Json(new { commandId = command.CommandId, tool = command.Tool, arguments });
                        }
                    }

                    if (DateTime.UtcNow >= giveUp)
                    {
                        return Results.NoContent();
                    }

                    try
                    {
                        await Task.Delay(500, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        return Results.NoContent();
                    }
                }
            });

            // POST /screen-help/result { "commandId": 7, "result": { } } -> 204
            group.MapPost("/result", async (HttpContext http, IDbContextFactory<ADefHelpDeskContext> db, IScreenHelpService screenHelp, CancellationToken ct) =>
            {
                var session = await SessionAsync(http, db, screenHelp, ct);

                if (session == null)
                {
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                }

                ResultRequest? body;
                try
                {
                    body = await http.Request.ReadFromJsonAsync<ResultRequest>(ct);
                }
                catch (JsonException)
                {
                    return Results.BadRequest();
                }

                if (body == null)
                {
                    return Results.BadRequest();
                }

                string result = body.Result.ValueKind == JsonValueKind.Undefined ? "{}" : body.Result.GetRawText();
                if (result.Length > 100000)
                {
                    result = "{\"ok\":false,\"error\":\"The page's answer was too large.\"}";
                }

                await using var context = await db.CreateDbContextAsync(ct);

                // Only this session's own commands can be answered
                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE ADefHelpDesk_AiScreenCommand SET ResultJson = {0}, CompletedUtc = {1} WHERE CommandID = {2} AND SessionID = {3} AND CompletedUtc IS NULL",
                    new object[] { result, DateTime.UtcNow, body.CommandId, session.SessionId }, ct);

                return Results.NoContent();
            });

            // POST /screen-help/stop -> 204
            group.MapPost("/stop", async (HttpContext http, IDbContextFactory<ADefHelpDeskContext> db, IScreenHelpService screenHelp, CancellationToken ct) =>
            {
                var session = await SessionAsync(http, db, screenHelp, ct);

                if (session != null)
                {
                    await using var context = await db.CreateDbContextAsync(ct);
                    await ScreenHelpService.EndSessionAsync(context, session.SessionId, ct);
                }

                return Results.NoContent();
            });
        }
    }
}
