// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#nullable disable

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using AdefHelpDeskBase.Models;
using ADefHelpDeskWebApp.Classes;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace ADefHelpDeskWebApp.Areas.Identity.Pages.Account
{
    [EnableRateLimiting(SecuritySetup.SignInPolicy)]
    public class LoginModel : PageModel
    {
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly ILogger<LoginModel> _logger;
        private readonly IConfiguration _config;

        public LoginModel(SignInManager<ApplicationUser> signInManager, ILogger<LoginModel> logger, IConfiguration config)
        {
            _signInManager = signInManager;
            _logger = logger;
            _config = config;
        }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        [BindProperty]
        public InputModel Input { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public IList<AuthenticationScheme> ExternalLogins { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public string ReturnUrl { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        [TempData]
        public string ErrorMessage { get; set; }

        /// <summary>
        ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
        ///     directly from your code. This API may change or be removed in future releases.
        /// </summary>
        public class InputModel
        {
            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Required]
            [Display(Name = "Username or email")]
            public string Email { get; set; }

            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Required]
            [DataType(DataType.Password)]
            public string Password { get; set; }

            /// <summary>
            ///     This API supports the ASP.NET Core Identity default UI infrastructure and is not intended to be used
            ///     directly from your code. This API may change or be removed in future releases.
            /// </summary>
            [Display(Name = "Remember me?")]
            public bool RememberMe { get; set; }

            /// <summary>The code from the registration email. Asked for only while the account is not verified.</summary>
            public string VerificationCode { get; set; }
        }

        /// <summary>True when the page must ask for the code from the registration email.</summary>
        public bool AskVerificationCode { get; set; }

        // Only the social logins that have a client ID set are offered,
        // on the first visit and again after a failed sign-in
        private async Task<IList<AuthenticationScheme>> ConfiguredExternalLoginsAsync()
        {
            var all = (await _signInManager.GetExternalAuthenticationSchemesAsync()).ToList();
            var configured = new List<AuthenticationScheme>();
            GeneralSettings settings = new GeneralSettings(GetConnectionString());

            if (!string.IsNullOrWhiteSpace(settings.GoogleClientID) && all.FirstOrDefault(x => x.Name == "Google") is { } google)
            {
                configured.Add(google);
            }

            if (!string.IsNullOrWhiteSpace(settings.MicrosoftClientID) && all.FirstOrDefault(x => x.Name == "Microsoft") is { } microsoft)
            {
                configured.Add(microsoft);
            }

            return configured;
        }

        public async Task OnGetAsync(string returnUrl = null)
        {
            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                ModelState.AddModelError(string.Empty, ErrorMessage);
            }

            returnUrl ??= Url.Content("~/");

            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            ExternalLogins = await ConfiguredExternalLoginsAsync();

            ReturnUrl = returnUrl;
        }

        public async Task<IActionResult> OnPostAsync(string returnUrl = null)
        {
            returnUrl ??= Url.Content("~/");

            ExternalLogins = await ConfiguredExternalLoginsAsync();

            if (ModelState.IsValid)
            {
                var account = await FindAccountAsync(Input.Email);

                // Verified registration: the emailed code is needed once, together with the password
                if (!await IsVerifiedAsync(account))
                {
                    return Page();
                }

                // Failures count towards the account lockout
                var result = await _signInManager.PasswordSignInAsync(account?.UserName ?? Input.Email, Input.Password, Input.RememberMe, lockoutOnFailure: true);
                if (result.Succeeded)
                {
                    _logger.LogInformation("User logged in.");
                    return LocalRedirect(returnUrl);
                }
                if (result.RequiresTwoFactor)
                {
                    return RedirectToPage("./LoginWith2fa", new { ReturnUrl = returnUrl, RememberMe = Input.RememberMe });
                }
                if (result.IsLockedOut)
                {
                    _logger.LogWarning("User account locked out.");
                    LogFailure(SecurityLog.LoginLockedOut, "Sign-in refused, account locked");
                    return RedirectToPage("./Lockout");
                }
                else
                {
                    LogFailure(SecurityLog.LoginFailed, "Failed sign-in");
                    ModelState.AddModelError(string.Empty, "Invalid login attempt.");
                    return Page();
                }
            }

            // If we got this far, something failed, redisplay form
            return Page();
        }

        private void LogFailure(string type, string message) =>
            SecurityLog.Write(GetConnectionString(), type, Input.Email, $"{message}: {SecurityLog.Clean(Input.Email, 256)} from {HttpContext.Connection.RemoteIpAddress}");

        /// <summary>
        /// Finds the account by username, or else by email address. Email addresses are not unique:
        /// when several accounts share one, none is chosen and the username is needed.
        /// </summary>
        private async Task<ApplicationUser> FindAccountAsync(string name)
        {
            var users = _signInManager.UserManager;
            var account = await users.FindByNameAsync(name);

            if (account != null)
            {
                return account;
            }

            string email = users.NormalizeEmail(name);
            var matches = await users.Users.Where(x => x.NormalizedEmail == email).Take(2).ToListAsync();
            return matches.Count == 1 ? matches[0] : null;
        }

        /// <summary>
        /// False when the account still waits for the code that was emailed at registration, and the right
        /// code was not entered. Only a visitor who knows the password learns that a code is needed.
        /// </summary>
        private async Task<bool> IsVerifiedAsync(ApplicationUser account)
        {
            if (!new GeneralSettings(GetConnectionString()).VerifiedRegistration)
            {
                return true;
            }

            var users = _signInManager.UserManager;

            if (account == null)
            {
                return true;
            }

            var options = new DbContextOptionsBuilder<ADefHelpDeskContext>().UseSqlServer(GetConnectionString()).Options;
            using var context = new ADefHelpDeskContext(options);
            var row = await context.AdefHelpDeskUsers.FirstOrDefaultAsync(x => x.Username == account.UserName);

            if (string.IsNullOrEmpty(row?.VerificationCode))
            {
                return true;
            }

            // A locked account or a wrong password is handled, and counted, by the normal sign-in
            if (await users.IsLockedOutAsync(account) || !await users.CheckPasswordAsync(account, Input.Password))
            {
                return true;
            }

            AskVerificationCode = true;
            string entered = (Input.VerificationCode ?? "").Trim();

            if (entered.Length == 0)
            {
                ModelState.AddModelError(string.Empty, "Please confirm your email address first: enter your password again, and the verification code we emailed to you.");
                return false;
            }

            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(entered), Encoding.UTF8.GetBytes(row.VerificationCode)))
            {
                // Wrong codes lock the account like wrong passwords do
                await users.AccessFailedAsync(account);
                LogFailure(SecurityLog.LoginFailed, "Wrong verification code");
                ModelState.AddModelError(string.Empty, "The verification code is not correct.");
                return false;
            }

            row.VerificationCode = null;
            await context.SaveChangesAsync();
            AskVerificationCode = false;
            return true;
        }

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
