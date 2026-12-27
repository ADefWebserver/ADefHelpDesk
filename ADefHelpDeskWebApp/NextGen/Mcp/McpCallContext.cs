#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.NextGen.Knowledge;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    /// <summary>What a tool needs from its caller. Checked on every call, from the database as it is now.</summary>
    public enum McpNeed { AnyUser, Staff, KbApprover, SuperUser }

    /// <summary>
    /// Every MCP tool runs through this: it loads the user and roles fresh, checks the
    /// right for this tool, calls the same services as the pages, and writes the tool
    /// name, user, outcome and time to the system log. Arguments and results are never logged.
    /// </summary>
    public sealed class McpCallContext
    {
        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        private readonly IHttpContextAccessor _http;
        private readonly IActorResolver _actors;
        private readonly IKnowledgeStore _kb;
        private readonly NextGenSettings _settings;
        private readonly IConfiguration _config;

        public McpCallContext(IHttpContextAccessor http, IActorResolver actors, IKnowledgeStore kb, NextGenSettings settings, IConfiguration config)
        {
            _http = http;
            _actors = actors;
            _kb = kb;
            _settings = settings;
            _config = config;
        }

        public string Connection => _config.GetConnectionString("DefaultConnection")!;
        public string ContentRoot => AppContext.BaseDirectory;

        public string BaseAddress
        {
            get
            {
                var request = _http.HttpContext?.Request;
                return request == null ? "" : $"{request.Scheme}://{request.Host}/";
            }
        }

        public async Task<string> RunAsync(string tool, McpNeed need, Func<HelpDeskActor, Task<object?>> work)
        {
            var watch = Stopwatch.StartNew();
            string userName = "[unknown]";
            string outcome = "ok";

            try
            {
                var principal = _http.HttpContext?.User;
                string scope = principal?.FindFirst(McpTokenAuthHandler.ScopeClaim)?.Value ?? "";

                if (!int.TryParse(principal?.FindFirst(McpTokenAuthHandler.UserIdClaim)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int userId))
                {
                    outcome = "refused";
                    throw new McpException("Not signed in.");
                }

                var actor = await _actors.FromUserIdAsync(userId, ActorChannel.Mcp);
                if (actor == null)
                {
                    outcome = "refused";
                    throw new McpException("Not permitted: the user no longer exists.");
                }

                userName = actor.UserName;

                // Administrator tools need a token made for the administrator endpoint
                bool allowed = need switch
                {
                    McpNeed.AnyUser => true,
                    McpNeed.Staff => McpScopes.IsAdminEndpoint(scope) && actor.IsStaff,
                    McpNeed.KbApprover => McpScopes.IsAdminEndpoint(scope) && await _kb.CanApproveAsync(actor),
                    McpNeed.SuperUser => scope == McpScopes.AdminManage && actor.IsSuperUser,
                    _ => false,
                };

                if (!allowed)
                {
                    outcome = "refused";
                    throw new McpException(need == McpNeed.SuperUser && actor.IsSuperUser
                        ? "Not permitted: this tool needs a token made for \"Administrator and management tools\"."
                        : "Not permitted: your account does not have the right for this tool.");
                }

                object? result = await work(actor);
                return result is string text ? text : JsonSerializer.Serialize(result, Json);
            }
            catch (McpException)
            {
                if (outcome == "ok")
                {
                    outcome = "refused";
                }
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                outcome = "refused";
                throw new McpException("Not permitted: " + ex.Message);
            }
            catch (Exception ex)
            {
                outcome = "error";
                throw new McpException("The tool failed: " + ex.GetBaseException().Message);
            }
            finally
            {
                Log.InsertSystemLog(Connection, "MCP", userName, $"MCP tool {tool} by {userName}: {outcome} ({watch.ElapsedMilliseconds} ms)");
            }
        }

        public async Task<NextGenOptions> OptionsAsync() => await _settings.GetAsync();

        /// <summary>Delete tools are destructive and need confirm: true.</summary>
        public static void RequireConfirm(bool confirm)
        {
            if (!confirm)
            {
                throw new McpException("This deletes data. Call the tool again with confirm set to true to go ahead.");
            }
        }

        public static McpException NotAvailable() => new("Not available: Next Generation App mode is off.");
    }
}
