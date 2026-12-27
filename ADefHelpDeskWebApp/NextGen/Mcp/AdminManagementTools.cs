#nullable enable
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using ADefHelpDeskWebApp.Logging;
using ADefHelpDeskWebApp.Models;
using AdefHelpDeskBase.Controllers;
using AdefHelpDeskBase.Models;
using Microsoft.AspNetCore.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    /// <summary>
    /// Administrator MCP endpoint: users, roles, tags, settings, API accounts, system
    /// files and system logs. Superusers only; role members without superuser are refused.
    /// Secrets are write-only: a tool can set a key or password, but never reads one.
    /// MCP cannot create MCP tokens or turn MCP on.
    /// </summary>
    [McpServerToolType]
    public sealed class AdminManagementTools
    {
        private readonly McpCallContext _mcp;
        private readonly UserManagerController _users;
        private readonly AiRoleService _roles;
        private readonly CategoryTreeController _tags;
        private readonly ApplicationSettingsController _appSettings;
        private readonly EmailAdminController _email;
        private readonly ApiSecurityController _api;
        private readonly NextGenAdminService _nextGen;
        private readonly ILogStore _logs;
        private readonly IWebHostEnvironment _env;

        public AdminManagementTools(McpCallContext mcp, UserManagerController users, AiRoleService roles, CategoryTreeController tags,
            ApplicationSettingsController appSettings, EmailAdminController email, ApiSecurityController api, NextGenAdminService nextGen,
            ILogStore logs, IWebHostEnvironment env)
        {
            _mcp = mcp;
            _users = users;
            _roles = roles;
            _tags = tags;
            _appSettings = appSettings;
            _email = email;
            _api = api;
            _nextGen = nextGen;
            _logs = logs;
            _env = env;
        }

        private string SystemFilesFolder => Path.Combine(_env.ContentRootPath, "SystemFiles");

        private static object Ok(DTOStatus status) => status.Success ? new { ok = true } : throw new McpException(status.StatusMessage ?? "The change was refused.");

        // ---- Users ------------------------------------------------------------

        /// <summary>A user without password, password hash or verification code.</summary>
        private static object Safe(DTOUser u) => new
        {
            u.userId, u.userName, u.firstName, u.lastName, u.email, u.isSuperUser,
            roles = (u.userRoles ?? new List<RoleDTO>()).Select(r => new { roleId = r.iD, r.roleName }),
        };

        [McpServerTool(Name = "list_users", ReadOnly = true), Description("Search users by name or email. Passwords are never returned.")]
        public Task<string> ListUsers(string search = "", int page = 1, int pageSize = 25) =>
            _mcp.RunAsync("list_users", McpNeed.SuperUser, _ =>
            {
                var result = UserManagerController.SearchUsersMethod(new SearchParameters
                {
                    searchString = search ?? "", rowsPerPage = Math.Clamp(pageSize, 1, 100), pageNumber = Math.Max(page, 1) - 1,   // SearchUsersMethod counts from 0
                }, _mcp.Connection);

                return Task.FromResult<object?>(new { total = result.totalRows, users = result.userList.Select(Safe) });
            });

        [McpServerTool(Name = "create_user"), Description("Create a user. roleIds are the roles the user belongs to.")]
        public Task<string> CreateUser(string userName, string firstName, string lastName, string email, string password, bool isSuperUser = false, int[]? roleIds = null) =>
            _mcp.RunAsync("create_user", McpNeed.SuperUser, async actor =>
                Ok(await _users.CreateUser(new DTOUser
                {
                    userName = userName, firstName = firstName, lastName = lastName, email = email, password = password, isSuperUser = isSuperUser,
                    userRoles = (roleIds ?? Array.Empty<int>()).Select(x => new RoleDTO { iD = x }).ToList(),
                }, actor.UserName, _mcp.BaseAddress)));

        [McpServerTool(Name = "update_user"), Description("Change a user's name, email, superuser flag or roles. Only the values you pass are changed. A password can be set but not read.")]
        public Task<string> UpdateUser(int userId, string? firstName = null, string? lastName = null, string? email = null, bool? isSuperUser = null, int[]? roleIds = null, string? newPassword = null) =>
            _mcp.RunAsync("update_user", McpNeed.SuperUser, actor =>
            {
                var current = UserManagerController.GetUserMethod(userId, _mcp.Connection);
                if (current == null || current.userId < 1)
                {
                    throw new McpException("User not found.");
                }

                current.firstName = firstName ?? current.firstName;
                current.lastName = lastName ?? current.lastName;
                current.email = email ?? current.email;
                current.isSuperUser = isSuperUser ?? current.isSuperUser;
                current.password = newPassword ?? "";

                if (roleIds != null)
                {
                    current.userRoles = roleIds.Select(x => new RoleDTO { iD = x }).ToList();
                }

                return Task.FromResult<object?>(Ok(_users.Put(userId, current, actor.UserName)));
            });

        [McpServerTool(Name = "delete_user", Destructive = true), Description("Delete a user. Needs confirm: true.")]
        public Task<string> DeleteUser(int userId, bool confirm = false) =>
            _mcp.RunAsync("delete_user", McpNeed.SuperUser, async actor =>
            {
                McpCallContext.RequireConfirm(confirm);
                return Ok(await _users.Delete(userId, actor.UserName));
            });

        // ---- Roles and role descriptions ---------------------------------------

        [McpServerTool(Name = "list_roles", ReadOnly = true), Description("List roles with the description of the tickets each handles, the catch-all flag and member count.")]
        public Task<string> ListRoles() =>
            _mcp.RunAsync("list_roles", McpNeed.SuperUser, async _ => (await _roles.GetAllAsync()).Select(x => new
            {
                roleId = x.RoleId, x.RoleName, x.TicketDescription, x.IsCatchAll, x.SuggestOnComments, canApproveKnowledgebase = x.CanApproveKb, members = x.MemberCount,
            }));

        [McpServerTool(Name = "create_role"), Description("Create a role, with a description of the tickets it handles.")]
        public Task<string> CreateRole(string roleName, string ticketDescription = "") =>
            _mcp.RunAsync("create_role", McpNeed.SuperUser, async actor =>
            {
                var created = RoleController.CreateRole(new RoleDTO { roleName = roleName, portalID = -1 }, _mcp.Connection);
                var saved = await _roles.SaveAsync(actor, created.iD, ticketDescription, false, false, false, null);
                return saved.Ok ? new { ok = true, roleId = created.iD } : throw new McpException(saved.Message ?? "The description could not be saved.");
            });

        [McpServerTool(Name = "update_role"), Description("Change a role's name, ticket description, catch-all flag or permissions. Only the values you pass are changed. There can be only one catch-all role.")]
        public Task<string> UpdateRole(int roleId, string? roleName = null, string? ticketDescription = null, bool? isCatchAll = null, bool? suggestOnComments = null, bool? canApproveKnowledgebase = null) =>
            _mcp.RunAsync("update_role", McpNeed.SuperUser, async actor =>
            {
                var role = (await _roles.GetAllAsync()).FirstOrDefault(x => x.RoleId == roleId) ?? throw new McpException("Role not found.");

                if (roleName != null)
                {
                    Ok(RoleController.UpdateRole(roleId, new RoleDTO { iD = roleId, roleName = roleName, portalID = -1 }, _mcp.Connection));
                }

                var saved = await _roles.SaveAsync(actor, roleId, ticketDescription ?? role.TicketDescription, isCatchAll ?? role.IsCatchAll,
                    suggestOnComments ?? role.SuggestOnComments, canApproveKnowledgebase ?? role.CanApproveKb, role.RowVer);
                return saved.Ok ? new { ok = true } : throw new McpException(saved.Message ?? "The role could not be saved.");
            });

        [McpServerTool(Name = "delete_role", Destructive = true), Description("Delete a role. The catch-all role and roles in use cannot be deleted. Needs confirm: true.")]
        public Task<string> DeleteRole(int roleId, bool confirm = false) =>
            _mcp.RunAsync("delete_role", McpNeed.SuperUser, _ =>
            {
                McpCallContext.RequireConfirm(confirm);
                return Task.FromResult<object?>(Ok(RoleController.DeleteRole(roleId, _mcp.Connection)));
            });

        // ---- Tags -------------------------------------------------------------

        [McpServerTool(Name = "list_tags", ReadOnly = true), Description("List the tag tree.")]
        public Task<string> ListTags() =>
            _mcp.RunAsync("list_tags", McpNeed.SuperUser, _ =>
            {
                object Node(CategoryDTO x) => new
                {
                    tagId = x.categoryId, name = x.label, x.selectable, requesterVisible = x.data?.requestorVisible,
                    children = (x.children ?? new List<CategoryDTO>()).Select(Node),
                };

                return Task.FromResult<object?>(_tags.GetCategoryTree(false, false, new List<int>()).Select(Node));
            });

        [McpServerTool(Name = "create_tag"), Description("Create a tag. parentId is the tag it sits under, or empty for the top level.")]
        public Task<string> CreateTag(string name, int? parentId = null, bool selectable = true, bool requesterVisible = true) =>
            _mcp.RunAsync("create_tag", McpNeed.SuperUser, _ =>
            {
                var created = CategoryController.CreateCategory(new CategoryNode { NodeName = name, ParentId = parentId, Selectable = selectable, RequestorVisible = requesterVisible }, _mcp.Connection);
                return Task.FromResult<object?>(new { ok = true, tagId = created.Id });
            });

        [McpServerTool(Name = "update_tag"), Description("Change a tag.")]
        public Task<string> UpdateTag(int tagId, string name, int? parentId = null, bool selectable = true, bool requesterVisible = true) =>
            _mcp.RunAsync("update_tag", McpNeed.SuperUser, _ =>
                Task.FromResult<object?>(Ok(CategoryController.UpdateCategory(tagId, new CategoryNode { Id = tagId, NodeName = name, ParentId = parentId, Selectable = selectable, RequestorVisible = requesterVisible }, _mcp.Connection))));

        [McpServerTool(Name = "delete_tag", Destructive = true), Description("Delete a tag. Needs confirm: true.")]
        public Task<string> DeleteTag(int tagId, bool confirm = false) =>
            _mcp.RunAsync("delete_tag", McpNeed.SuperUser, _ =>
            {
                McpCallContext.RequireConfirm(confirm);
                return Task.FromResult<object?>(Ok(CategoryController.DeleteCategory(tagId, _mcp.Connection)));
            });

        // ---- Application settings ---------------------------------------------

        [McpServerTool(Name = "get_application_settings", ReadOnly = true), Description("Application settings. Secrets are not returned, only whether each is set.")]
        public Task<string> GetApplicationSettings() =>
            _mcp.RunAsync("get_application_settings", McpNeed.SuperUser, actor =>
            {
                var s = _appSettings.GetSettings(actor.UserName, _mcp.BaseAddress.TrimEnd('/'));
                return Task.FromResult<object?>(new
                {
                    s.applicationName, s.fileUploadPath, storageFileType = s.storagefiletype, s.uploadPermission, s.allowRegistration, s.verifiedRegistration,
                    version = s.versionnumber, s.googleClientId, s.microsoftClientId,
                    azureStorageConnectionIsSet = !string.IsNullOrEmpty(s.azurestorageconnection),
                    googleClientSecretIsSet = !string.IsNullOrEmpty(s.googleClientSecret),
                    microsoftClientSecretIsSet = !string.IsNullOrEmpty(s.microsoftClientSecret),
                });
            });

        [McpServerTool(Name = "update_application_settings"), Description("Change application settings. Only the values you pass are changed. Secrets can be set here but never read.")]
        public Task<string> UpdateApplicationSettings(string? applicationName = null, string? fileUploadPath = null, string? storageFileType = null,
            string? azureStorageConnection = null, string? uploadPermission = null, bool? allowRegistration = null, bool? verifiedRegistration = null,
            string? googleClientId = null, string? googleClientSecret = null, string? microsoftClientId = null, string? microsoftClientSecret = null) =>
            _mcp.RunAsync("update_application_settings", McpNeed.SuperUser, actor =>
            {
                var s = _appSettings.GetSettings(actor.UserName, _mcp.BaseAddress.TrimEnd('/'));
                s.applicationName = applicationName ?? s.applicationName;
                s.fileUploadPath = fileUploadPath ?? s.fileUploadPath;
                s.storagefiletype = storageFileType ?? s.storagefiletype;
                s.azurestorageconnection = azureStorageConnection ?? s.azurestorageconnection;
                s.uploadPermission = uploadPermission ?? s.uploadPermission;
                s.allowRegistration = allowRegistration ?? s.allowRegistration;
                s.verifiedRegistration = verifiedRegistration ?? s.verifiedRegistration;
                s.googleClientId = googleClientId ?? s.googleClientId;
                s.googleClientSecret = googleClientSecret ?? s.googleClientSecret;
                s.microsoftClientId = microsoftClientId ?? s.microsoftClientId;
                s.microsoftClientSecret = microsoftClientSecret ?? s.microsoftClientSecret;

                var result = _appSettings.SetSettings(s, actor.UserName);
                return Task.FromResult<object?>(result.valid ? new { ok = true } : throw new McpException(result.status));
            });

        // ---- Email settings ---------------------------------------------------

        [McpServerTool(Name = "get_email_settings", ReadOnly = true), Description("SMTP settings. The password is not returned, only whether it is set.")]
        public Task<string> GetEmailSettings() =>
            _mcp.RunAsync("get_email_settings", McpNeed.SuperUser, _ =>
            {
                var s = _email.SMTPSettings();
                return Task.FromResult<object?>(new
                {
                    s.smtpServer, s.smtpAuthentication, s.smtpSecure, s.smtpUserName, s.smtpFromEmail, smtpPasswordIsSet = !string.IsNullOrEmpty(s.smtpPassword),
                });
            });

        [McpServerTool(Name = "update_email_settings"), Description("Change SMTP settings. Only the values you pass are changed. sendTestEmail true sends a test message instead of only saving.")]
        public Task<string> UpdateEmailSettings(string? smtpServer = null, string? smtpAuthentication = null, bool? smtpSecure = null, string? smtpUserName = null,
            string? smtpPassword = null, string? smtpFromEmail = null, bool sendTestEmail = false) =>
            _mcp.RunAsync("update_email_settings", McpNeed.SuperUser, _ =>
            {
                var s = _email.SMTPSettings();
                s.smtpServer = smtpServer ?? s.smtpServer;
                s.smtpAuthentication = smtpAuthentication ?? s.smtpAuthentication;
                s.smtpSecure = smtpSecure.HasValue ? smtpSecure.Value.ToString() : s.smtpSecure;
                s.smtpUserName = smtpUserName ?? s.smtpUserName;
                s.smtpPassword = smtpPassword ?? s.smtpPassword;
                s.smtpFromEmail = smtpFromEmail ?? s.smtpFromEmail;
                s.updateType = sendTestEmail ? "Test" : "Save";

                var result = _email.SMTPSetting(s, _mcp.BaseAddress);
                return Task.FromResult<object?>(result.smtpValid ? new { ok = true, status = result.smtpStatus } : throw new McpException(result.smtpStatus));
            });

        // ---- Next Generation settings -----------------------------------------

        [McpServerTool(Name = "get_nextgen_settings", ReadOnly = true), Description("Next Generation App settings and the checks that must pass before the mode can be turned on. The AI key is not returned.")]
        public Task<string> GetNextGenSettings() =>
            _mcp.RunAsync("get_nextgen_settings", McpNeed.SuperUser, async actor =>
            {
                var s = await _nextGen.GetAsync(actor);
                var checks = await _nextGen.CheckAsync(actor);
                return new
                {
                    s.Enabled, s.AiName, s.AnswerNewTickets, s.SuggestOnComments, s.KnowledgebaseEnabled, s.PublicBaseUrl, s.IdleCloseHours, s.DailyTurnsPerCustomer,
                    s.InsightsEnabled, s.AiProvider, s.AiModel, s.AiEndpoint, aiKeyIsSet = s.AiKeyIsSet, s.AiTested,
                    mcpCustomerEnabled = s.McpCustomerEnabled, mcpAdminEnabled = s.McpAdminEnabled, s.ScreenHelpEnabled, s.WebMcpEnabled,
                    checks = checks.Select(x => new { x.Key, x.Ok, x.Message }),
                };
            });

        [McpServerTool(Name = "update_nextgen_settings"), Description("Change Next Generation App settings. Only the values you pass are changed. The AI key can be set but never read. The MCP switches cannot be changed through MCP.")]
        public Task<string> UpdateNextGenSettings(bool? enabled = null, string? aiName = null, bool? answerNewTickets = null, string? suggestOnComments = null,
            bool? knowledgebaseEnabled = null, string? publicBaseUrl = null, int? idleCloseHours = null, int? dailyTurnsPerCustomer = null, bool? insightsEnabled = null,
            string? aiProvider = null, string? aiModel = null, string? aiEndpoint = null, string? aiApiKey = null) =>
            _mcp.RunAsync("update_nextgen_settings", McpNeed.SuperUser, async actor =>
            {
                // The MCP switches keep the values they have: MCP cannot turn MCP on
                var s = await _nextGen.GetAsync(actor);
                s.Enabled = enabled ?? s.Enabled;
                s.AiName = aiName ?? s.AiName;
                s.AnswerNewTickets = answerNewTickets ?? s.AnswerNewTickets;
                s.SuggestOnComments = suggestOnComments ?? s.SuggestOnComments;
                s.KnowledgebaseEnabled = knowledgebaseEnabled ?? s.KnowledgebaseEnabled;
                s.PublicBaseUrl = publicBaseUrl ?? s.PublicBaseUrl;
                s.IdleCloseHours = idleCloseHours ?? s.IdleCloseHours;
                s.DailyTurnsPerCustomer = dailyTurnsPerCustomer ?? s.DailyTurnsPerCustomer;
                s.InsightsEnabled = insightsEnabled ?? s.InsightsEnabled;
                s.AiProvider = aiProvider ?? s.AiProvider;
                s.AiModel = aiModel ?? s.AiModel;
                s.AiEndpoint = aiEndpoint ?? s.AiEndpoint;
                s.NewAiApiKey = aiApiKey ?? "";

                var result = await _nextGen.SaveAsync(actor, s);
                return new { ok = result.Ok, message = result.Message };
            });

        [McpServerTool(Name = "test_ai_connection"), Description("Test the saved AI connection. It must pass before Next Generation App mode can be turned on.")]
        public Task<string> TestAiConnection() =>
            _mcp.RunAsync("test_ai_connection", McpNeed.SuperUser, async actor =>
            {
                var result = await _nextGen.TestAiAsync(actor);
                return new { ok = result.Ok, message = result.Message };
            });

        // ---- API accounts -----------------------------------------------------

        [McpServerTool(Name = "list_api_accounts", ReadOnly = true), Description("List the external API accounts and their permissions. Passwords are not returned.")]
        public Task<string> ListApiAccounts() =>
            _mcp.RunAsync("list_api_accounts", McpNeed.SuperUser, actor =>
                Task.FromResult<object?>(_api.Get(actor.UserName).Select(x => new
                {
                    x.id, x.username, x.contactName, x.contactCompany, x.contactWebsite, x.contactEmail, x.contactPhone, x.isActive,
                    permissions = (x.permissions ?? new List<Permission>()).Where(p => p.isEnabled).Select(p => p.permissionLabel),
                })));

        [McpServerTool(Name = "save_api_account"), Description("Create an API account (id 0) or change one. permissions are the labels of the permissions to enable. The password can be set but never read; leave it empty to keep the current one.")]
        public Task<string> SaveApiAccount(int id, string username, string password = "", string contactName = "", string contactCompany = "", string contactWebsite = "",
            string contactEmail = "", string contactPhone = "", bool isActive = true, string[]? permissions = null) =>
            _mcp.RunAsync("save_api_account", McpNeed.SuperUser, actor =>
            {
                var wanted = new HashSet<string>(permissions ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
                var account = new ApiSecurityDTO
                {
                    id = id, username = username, password = password, contactName = contactName, contactCompany = contactCompany, contactWebsite = contactWebsite,
                    contactEmail = contactEmail, contactPhone = contactPhone, isActive = isActive,
                    permissions = _api.DefaultPermissions().Select(p => new Permission { permissionLabel = p.permissionLabel, isEnabled = wanted.Contains(p.permissionLabel) }).ToList(),
                };

                return Task.FromResult<object?>(Ok(id > 0 ? _api.Put(id, account, actor.UserName) : _api.Post(account, actor.UserName)));
            });

        [McpServerTool(Name = "delete_api_account", Destructive = true), Description("Delete an API account. Needs confirm: true.")]
        public Task<string> DeleteApiAccount(int id, bool confirm = false) =>
            _mcp.RunAsync("delete_api_account", McpNeed.SuperUser, actor =>
            {
                McpCallContext.RequireConfirm(confirm);
                return Task.FromResult<object?>(Ok(_api.Delete(id, actor.UserName)));
            });

        // ---- System files -----------------------------------------------------

        [McpServerTool(Name = "list_system_files", ReadOnly = true), Description("List the system files (email templates, privacy statement, terms of use).")]
        public Task<string> ListSystemFiles() =>
            _mcp.RunAsync("list_system_files", McpNeed.SuperUser, _ =>
                Task.FromResult<object?>(Directory.GetFiles(SystemFilesFolder).Select(Path.GetFileName).OrderBy(x => x)));

        [McpServerTool(Name = "get_system_file", ReadOnly = true), Description("Read a system file.")]
        public Task<string> GetSystemFile(string fileName) =>
            _mcp.RunAsync("get_system_file", McpNeed.SuperUser, _ =>
            {
                var result = FilesController.GetFileContentMethod(new DTONode { data = Path.GetFileName(fileName ?? "") }, SystemFilesFolder);
                return Task.FromResult<object?>(result.isSuccess ? new { fileName = Path.GetFileName(fileName), content = result.message } : throw new McpException("File not found."));
            });

        [McpServerTool(Name = "update_system_file"), Description("Replace the text of a system file. Only .txt files in the system files folder.")]
        public Task<string> UpdateSystemFile(string fileName, string content) =>
            _mcp.RunAsync("update_system_file", McpNeed.SuperUser, async _ =>
            {
                string name = Path.GetFileName(fileName ?? "");
                string? path = FileUtility.ContainedPath(SystemFilesFolder, name);

                if (path == null || !string.Equals(Path.GetExtension(name), ".txt", StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpException("Only .txt files in the system files folder can be changed.");
                }

                await File.WriteAllTextAsync(path, content ?? "");
                return new { ok = true };
            });

        // ---- System logs ------------------------------------------------------

        [McpServerTool(Name = "search_system_logs", ReadOnly = true), Description("Read the system log, newest first. Optional filters: UTC dates, log type and text in the message. Pass the returned continuation to read on.")]
        public Task<string> SearchSystemLogs(DateTime? fromUtc = null, DateTime? toUtc = null, string? logType = null, string? contains = null, int pageSize = 50, string? continuation = null) =>
            _mcp.RunAsync("search_system_logs", McpNeed.SuperUser, async _ =>
            {
                var page = await _logs.ReadSystemAsync(new SystemLogQuery(fromUtc, toUtc, logType, contains, Math.Clamp(pageSize, 1, 200)), continuation);
                return new { rows = page.Rows.Select(x => new { x.CreatedUtc, x.LogType, x.UserName, x.Message }), page.Continuation };
            });
    }
}
