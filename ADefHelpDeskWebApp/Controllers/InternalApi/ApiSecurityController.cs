//
// ADefHelpDesk.com
// Copyright (c) 2024
// by Michael Washington
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions 
// of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED 
// TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL 
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
//
//
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text;
using Microsoft.Extensions.Options;
using AdefHelpDeskBase.Models;
using ADefHelpDeskWebApp.Models;
using ADefHelpDeskWebApp.Classes;
using Microsoft.Extensions.Configuration;
using AdefHelpDeskBase.Models.DataContext;
using AdefHelpDeskBase.Controllers.WebInterface;
using System.Collections;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace ADefHelpDeskWebApp.Controllers.InternalApi
{
    public class ApiSecurityController
    {
        // Passwords are stored as a hash. Rows without the prefix are from an earlier version and hold
        // the password itself; they are replaced by a hash when the account is next used.
        private const string HashPrefix = "v1:";
        public const int MinimumPasswordLength = 16;
        private static readonly PasswordHasher<AdefHelpDeskApiSecurity> Hasher = new();
        private static readonly string UnknownUserHash = Hasher.HashPassword(null, Guid.NewGuid().ToString());

        private IConfiguration _config { get; set; }

        public ApiSecurityController(IConfiguration config)
        {
            _config = config;
        }

        #region public List<ApiSecurityDTO> Get(string CurrentUserName)
        public List<ApiSecurityDTO> Get(string CurrentUserName)
        {
            // Collection to hold ApiSecuritys
            List<ApiSecurityDTO> colApiSecurityDTOs = new List<ApiSecurityDTO>();

            // Must be a Super Administrator to call this Method
            if (!UtilitySecurity.IsSuperUser(CurrentUserName, GetConnectionString()))
            {
                return colApiSecurityDTOs;
            }

            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
            optionsBuilder.UseSqlServer(GetConnectionString());

            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
            {
                // This returns all ApiSecuritys in the database 
                colApiSecurityDTOs = (from objApiSecurity in context.AdefHelpDeskApiSecurity
                                      .Include(x => x.AdefHelpDeskApiSecurityPermission)
                                      select new ApiSecurityDTO
                                      {
                                          id = objApiSecurity.Id,
                                          username = objApiSecurity.Username,
                                          contactName = objApiSecurity.ContactName,
                                          contactCompany = objApiSecurity.ContactCompany,
                                          contactWebsite = objApiSecurity.ContactWebsite,
                                          contactEmail = objApiSecurity.ContactEmail,
                                          contactPhone = objApiSecurity.ContactPhone,
                                          password = "", // Never returned
                                          isActive = objApiSecurity.IsActive,
                                          permissions = objApiSecurity.AdefHelpDeskApiSecurityPermission.Select(x => new Permission
                                          {
                                              permissionLabel = x.PermissionName,
                                              isEnabled = x.IsEnabled
                                          }).ToList() ?? new List<Permission>()
                                      }).OrderBy(x => x.username).ToList();

            }

            return colApiSecurityDTOs;
        }
        #endregion

        #region public List<Permission> DefaultPermissions()
        public List<Permission> DefaultPermissions()
        {
            List<Permission> colPermissions = new List<Permission>();

            colPermissions.Add(new Permission { permissionLabel = "ShowDashboard", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "SearchTasks", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "CreateTask", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "UpdateTask", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "CreateUpdateTaskDetail", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetTask", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetTaskDetail", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "DeleteTask", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "DeleteTaskDetail", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "SearchUsers", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "ValidateUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "MigrateUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "CreateUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "UpdateUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "DeleteUser", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetCategoryNodes", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "CreateCategory", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "UpdateCategory", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "DeleteCategory", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetRoles", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "UpdateRole", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "CreateRole", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "DeleteRole", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "SystemFiles", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetSystemFile", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "GetFile", isEnabled = false });
            colPermissions.Add(new Permission { permissionLabel = "SystemLogs", isEnabled = false });

            return colPermissions;
        }
        #endregion

        #region public DTOStatus Put(int id, ApiSecurityDTO ApiSecurityDTO, string CurrentUserName)
        public DTOStatus Put(int id, ApiSecurityDTO ApiSecurityDTO, string CurrentUserName)
        {
            // Must be a Super Administrator to call this Method
            if (!UtilitySecurity.IsSuperUser(CurrentUserName, GetConnectionString()))
            {
                return new DTOStatus();
            }

            // Status to return
            DTOStatus objDTOStatus = new DTOStatus();
            objDTOStatus.StatusMessage = "Failure";
            objDTOStatus.Success = false;

            #region Validate
            // An empty password means: keep the current one
            string strNewPassword = (ApiSecurityDTO.password ?? "").Trim();

            if (strNewPassword.Length > 0 && strNewPassword.Length < MinimumPasswordLength)
            {
                objDTOStatus.StatusMessage = $"Error: A password of at least {MinimumPasswordLength} characters is required.";
                objDTOStatus.Success = false;
                return objDTOStatus;
            }
            #endregion

            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
            optionsBuilder.UseSqlServer(GetConnectionString());

            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
            {
                var existingApiSecurity = context.AdefHelpDeskApiSecurity.SingleOrDefault(x => x.Id == id);
                if (existingApiSecurity == null)
                {
                    objDTOStatus.StatusMessage = $"Not Found";
                    objDTOStatus.Success = false;
                    return objDTOStatus;
                }

                // Update the ApiSecurity 
                existingApiSecurity.ContactName = ApiSecurityDTO.contactName;
                existingApiSecurity.ContactCompany = ApiSecurityDTO.contactCompany;
                existingApiSecurity.ContactWebsite = ApiSecurityDTO.contactWebsite;
                existingApiSecurity.ContactEmail = ApiSecurityDTO.contactEmail;
                existingApiSecurity.ContactPhone = ApiSecurityDTO.contactPhone;
                existingApiSecurity.IsActive = ApiSecurityDTO.isActive;

                if (strNewPassword.Length > 0)
                {
                    existingApiSecurity.Password = HashPrefix + Hasher.HashPassword(existingApiSecurity, strNewPassword);
                }

                context.Entry(existingApiSecurity).State = EntityState.Modified;

                try
                {
                    context.SaveChanges();
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    objDTOStatus.StatusMessage = ex.GetBaseException().Message;
                    objDTOStatus.Success = false;
                    return objDTOStatus;
                }
                catch (Exception ex)
                {
                    objDTOStatus.StatusMessage = ex.GetBaseException().Message;
                    objDTOStatus.Success = false;
                    return objDTOStatus;
                }

                // Log to the System Log
                Log.InsertSystemLog(
                    GetConnectionString(),
                    Constants.WebAPIAccountUpdated,
                    CurrentUserName,
                    $"({CurrentUserName}) Updated Username: {ApiSecurityDTO.username}");

                // Update Permissions
                // Clear existing Permissions
                var PermissionsToDelete = context.AdefHelpDeskApiSecurityPermission
                    .Where(x => x.ApiSecurityUser == id).ToList();

                foreach (var permission in PermissionsToDelete)
                {
                    context.AdefHelpDeskApiSecurityPermission.DeleteByKey(permission);
                }
                context.SaveChanges();

                // Add new Permissions
                foreach (var permission in ApiSecurityDTO.permissions.OrderBy(p => p.permissionLabel).ToList())
                {
                    var newApiSecurityPermission = new AdefHelpDeskApiSecurityPermission();
                    newApiSecurityPermission.ApiSecurityUser = id;
                    newApiSecurityPermission.PermissionName = permission.permissionLabel;
                    newApiSecurityPermission.IsEnabled = permission.isEnabled;
                    context.AdefHelpDeskApiSecurityPermission.Add(newApiSecurityPermission);
                }
                context.SaveChanges();
            }

            objDTOStatus.StatusMessage = "";
            objDTOStatus.Success = true;

            return objDTOStatus;
        }
        #endregion

        #region public DTOStatus Post(ApiSecurityDTO ApiSecurityDTO, string CurrentUserName)
        public DTOStatus Post(ApiSecurityDTO ApiSecurityDTO, string CurrentUserName)
        {
            // Must be a Super Administrator to call this Method
            if (!UtilitySecurity.IsSuperUser(CurrentUserName, GetConnectionString()))
            {
                return new DTOStatus();
            }

            // Status to return
            DTOStatus objDTOStatus = new DTOStatus();
            objDTOStatus.StatusMessage = "Failure";
            objDTOStatus.Success = false;

            #region Validate
            if (
                (ApiSecurityDTO.username == null || ApiSecurityDTO.username == "") ||
                (ApiSecurityDTO.password == null || ApiSecurityDTO.password == "")
                )
            {
                objDTOStatus.StatusMessage = $"Error: A Username and Password are required.";
                objDTOStatus.Success = false;
                return objDTOStatus;
            }

            if (ApiSecurityDTO.password.Trim().Length < MinimumPasswordLength)
            {
                objDTOStatus.StatusMessage = $"Error: A password of at least {MinimumPasswordLength} characters is required.";
                objDTOStatus.Success = false;
                return objDTOStatus;
            }
            #endregion

            try
            {
                var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
                optionsBuilder.UseSqlServer(GetConnectionString());

                using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
                {
                    // Check for duplicate Username
                    var existingApiSecurity = context.AdefHelpDeskApiSecurity.SingleOrDefault(x => x.Username == ApiSecurityDTO.username);
                    if (existingApiSecurity != null)
                    {
                        objDTOStatus.StatusMessage = $"Error: The username {ApiSecurityDTO.username} is already used";
                        objDTOStatus.Success = false;
                        return objDTOStatus;
                    }

                    var newApiSecurityDTO = new AdefHelpDeskApiSecurity();

                    newApiSecurityDTO.Username = ApiSecurityDTO.username.Trim();
                    newApiSecurityDTO.Password = HashPrefix + Hasher.HashPassword(newApiSecurityDTO, ApiSecurityDTO.password.Trim());
                    newApiSecurityDTO.ContactName = ApiSecurityDTO.contactName;
                    newApiSecurityDTO.ContactCompany = ApiSecurityDTO.contactCompany;
                    newApiSecurityDTO.ContactWebsite = ApiSecurityDTO.contactWebsite;
                    newApiSecurityDTO.ContactEmail = ApiSecurityDTO.contactEmail;
                    newApiSecurityDTO.ContactPhone = ApiSecurityDTO.contactPhone;
                    newApiSecurityDTO.IsActive = ApiSecurityDTO.isActive;

                    context.AdefHelpDeskApiSecurity.Add(newApiSecurityDTO);
                    context.SaveChanges();

                    ApiSecurityDTO.id = newApiSecurityDTO.Id;

                    // Log to the System Log
                    Log.InsertSystemLog(
                        GetConnectionString(),
                        Constants.WebAPIAccountCreated,
                        CurrentUserName,
                        $"({CurrentUserName}) Created Username: {newApiSecurityDTO.Username}");

                    // Update Permissions

                    // Clear existing Permissions
                    var PermissionsToDelete = context.AdefHelpDeskApiSecurityPermission
                        .Where(x => x.ApiSecurityUser == ApiSecurityDTO.id).ToList();

                    foreach (var permission in PermissionsToDelete)
                    {
                        context.AdefHelpDeskApiSecurityPermission.Remove(permission);
                    }
                    context.SaveChanges();

                    // Add new Permissions
                    foreach (var permission in ApiSecurityDTO.permissions.OrderBy(p => p.permissionLabel).ToList())
                    {
                        var newApiSecurityPermission = new AdefHelpDeskApiSecurityPermission();
                        newApiSecurityPermission.ApiSecurityUser = newApiSecurityDTO.Id;
                        newApiSecurityPermission.PermissionName = permission.permissionLabel;
                        newApiSecurityPermission.IsEnabled = permission.isEnabled;
                        context.AdefHelpDeskApiSecurityPermission.Add(newApiSecurityPermission);
                    }
                    context.SaveChanges();
                }

                objDTOStatus.StatusMessage = "";
                objDTOStatus.Success = true;
            }
            catch (Exception ex)
            {
                objDTOStatus.StatusMessage = ex.GetBaseException().Message;
                objDTOStatus.Success = false;
                return objDTOStatus;
            }

            return objDTOStatus;
        }
        #endregion

        #region public DTOStatus Delete(int id, string CurrentUserName)
        public DTOStatus Delete(int id, string CurrentUserName)
        {
            DTOStatus objDTOStatus = new DTOStatus();

            // Must be a Super Administrator to call this Method
            if (!UtilitySecurity.IsSuperUser(CurrentUserName, GetConnectionString()))
            {
                return objDTOStatus;
            }

            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
            optionsBuilder.UseSqlServer(GetConnectionString());

            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
            {
                var objApiSecurity = context.AdefHelpDeskApiSecurity.SingleOrDefault(x => x.Id == id);

                if (objApiSecurity == null)
                {
                    objDTOStatus.StatusMessage = $"Not Found";
                    objDTOStatus.Success = false;
                    return objDTOStatus;
                }

                context.AdefHelpDeskApiSecurity.Remove(objApiSecurity);
                context.SaveChanges();

                // Log to the System Log
                Log.InsertSystemLog(
                    GetConnectionString(),
                    Constants.WebAPIAccountDeleted,
                    CurrentUserName,
                    $"({CurrentUserName}) Deleted Username: {objApiSecurity.Username}");
            }

            objDTOStatus.StatusMessage = "Deleted User";
            objDTOStatus.Success = true;
            return objDTOStatus;
        }
        #endregion

        #region public ApiSecurityDTO Validate(ApiToken userCredentials)
        public ApiSecurityDTO Validate(ApiToken userCredentials)
        {
            if (string.IsNullOrEmpty(userCredentials?.UserName) || string.IsNullOrEmpty(userCredentials.Password))
            {
                return new ApiSecurityDTO();
            }

            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
            optionsBuilder.UseSqlServer(GetConnectionString());

            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
            {
                // First check the ApplicationGUID
                string strApplicationGUID = context.AdefHelpDeskSettings
                    .Where(x => x.SettingName == "ApplicationGUID").Select(x => x.SettingValue).FirstOrDefault();

                if (string.IsNullOrEmpty(strApplicationGUID) || userCredentials.ApplicationGUID != strApplicationGUID)
                {
                    return new ApiSecurityDTO();
                }

                var objApiSecurity = context.AdefHelpDeskApiSecurity
                    .Include(x => x.AdefHelpDeskApiSecurityPermission)
                    .FirstOrDefault(x => x.Username.ToLower() == userCredentials.UserName.ToLower());

                if (objApiSecurity == null)
                {
                    // The same work as for a known name, so that the time does not tell which names exist
                    Hasher.VerifyHashedPassword(null, UnknownUserHash, userCredentials.Password);
                    return new ApiSecurityDTO();
                }

                if (!PasswordMatches(objApiSecurity, userCredentials.Password))
                {
                    return new ApiSecurityDTO();
                }

                if (!objApiSecurity.Password.StartsWith(HashPrefix, StringComparison.Ordinal))
                {
                    objApiSecurity.Password = HashPrefix + Hasher.HashPassword(objApiSecurity, userCredentials.Password);
                    context.SaveChanges();
                }

                return new ApiSecurityDTO
                {
                    id = objApiSecurity.Id,
                    username = objApiSecurity.Username,
                    contactName = objApiSecurity.ContactName,
                    contactCompany = objApiSecurity.ContactCompany,
                    contactWebsite = objApiSecurity.ContactWebsite,
                    contactEmail = objApiSecurity.ContactEmail,
                    contactPhone = objApiSecurity.ContactPhone,
                    password = "",
                    isActive = objApiSecurity.IsActive,
                    permissions = objApiSecurity.AdefHelpDeskApiSecurityPermission.Select(x => new Permission
                    {
                        permissionLabel = x.PermissionName,
                        isEnabled = x.IsEnabled
                    }).ToList()
                };
            }
        }

        private static bool PasswordMatches(AdefHelpDeskApiSecurity account, string password)
        {
            string stored = account.Password ?? "";

            if (stored.StartsWith(HashPrefix, StringComparison.Ordinal))
            {
                return Hasher.VerifyHashedPassword(account, stored.Substring(HashPrefix.Length), password) != PasswordVerificationResult.Failed;
            }

            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(password));
        }
        #endregion

        #region public bool HasPermission(int id, string PermissionName)
        /// <summary>Read from the database on every call, so that a permission that was taken away stops working at once.</summary>
        public bool HasPermission(int id, string PermissionName)
        {
            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
            optionsBuilder.UseSqlServer(GetConnectionString());

            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
            {
                return context.AdefHelpDeskApiSecurityPermission
                    .Any(x => x.ApiSecurityUser == id && x.PermissionName == PermissionName && x.IsEnabled);
            }
        }
        #endregion

        public const string MissingEncryptionKey = "[No KEY - NOW INSTALLING ADefHelpDesk]";

        #region public static string GetAPIEncryptionKeyKey(string ConnectionString)
        public static string GetAPIEncryptionKeyKey(string ConnectionString)
        {
            string APIEncryptionKeyKey = "";

            try
            {
                var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
                optionsBuilder.UseSqlServer(ConnectionString);

                using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
                {
                    var result = context.AdefHelpDeskSettings.Where(x => x.SettingName == "APIEncryptionKeyKey").FirstOrDefault();

                    if (result != null)
                    {
                        APIEncryptionKeyKey = result.SettingValue;
                    }
                    else
                    {
                        APIEncryptionKeyKey = MissingEncryptionKey;
                    }
                }
            }
            catch
            {
                APIEncryptionKeyKey = MissingEncryptionKey;
            }

            return APIEncryptionKeyKey;
        }
        #endregion

        // Utility

        #region private string GetConnectionString()
        private string GetConnectionString()
        {
            // Use this method to make sure we get the latest one
            string strConnectionString = "ERRROR:UNSET-CONECTION-STRING";

            try
            {
                strConnectionString = _config.GetConnectionString("DefaultConnection");
            }
            catch
            {
                // Do nothing
            }

            return strConnectionString;
        }
        #endregion
    }
}
