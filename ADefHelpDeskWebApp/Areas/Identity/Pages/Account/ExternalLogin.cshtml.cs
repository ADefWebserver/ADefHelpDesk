// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#nullable disable

using System;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using AdefHelpDeskBase.Models;
using AdefHelpDeskBase.Models.DataContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;
using ADefHelpDeskWebApp.Classes;

//#1 If there is an external login just log the person in
//#2 If there is not an existing external login, but there is an existing account (based on email not username) require the person to enter their existing username and password to associate the account and create an external login
//#3 If there is not an existing external login and there is not is an existing account (based on email not username) create a new account and an external login

namespace ADefHelpDeskWebApp.Areas.Identity.Pages.Account
{
    [AllowAnonymous]
    [EnableRateLimiting(SecuritySetup.SignInPolicy)]
    public class ExternalLoginModel : PageModel
    {
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IUserStore<ApplicationUser> _userStore;
        private readonly IUserEmailStore<ApplicationUser> _emailStore;
        private readonly IEmailSender _emailSender;
        private readonly ILogger<ExternalLoginModel> _logger;
        private IConfiguration _configuration { get; set; }

        public ExternalLoginModel(
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager,
            IUserStore<ApplicationUser> userStore,
            ILogger<ExternalLoginModel> logger,
            IEmailSender emailSender,
            IConfiguration configuration)
        {
            _signInManager = signInManager;
            _userManager = userManager;
            _userStore = userStore;
            _emailStore = GetEmailStore();
            _logger = logger;
            _emailSender = emailSender;
            _configuration = configuration;
        }

        [BindProperty]
        public InputModel Input { get; set; }
        public string ProviderDisplayName { get; set; }
        public string ReturnUrl { get; set; }

        [TempData]
        public string ErrorMessage { get; set; }

        [ViewData]
        public string AssociateExistingAccount { get; set; } = "false";

        public class InputModel
        {
            [Required]
            [EmailAddress]
            public string Email { get; set; }

            [DataType(DataType.Password)]
            public string Password { get; set; }
        }

        public IActionResult OnGet() {
            return RedirectToPage("./Login");
        } 

        public IActionResult OnPost(string provider, string returnUrl = null)
        {
            // Request a redirect to the external login provider.
            var redirectUrl =
                Url.Page("./ExternalLogin", pageHandler: "Callback", values: new { returnUrl });

            var properties =
                _signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);

            return new ChallengeResult(provider, properties);
        }

        public async Task<IActionResult> OnGetCallbackAsync(string returnUrl = null, string remoteError = null)
        {
            returnUrl = returnUrl ?? Url.Content("~/");
            if (remoteError != null)
            {
                ErrorMessage = $"Error from external provider: {remoteError}";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                ErrorMessage = "Error loading external login information.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            // Step #1: If an external login exists, log the user in directly
            var result = await _signInManager.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: true);
            if (result.Succeeded)
            {
                return LocalRedirect(returnUrl);
            }

            // Step #2 and #3: Check if there's an account associated with the email
            string email = info.Principal.FindFirstValue(ClaimTypes.Email);
            if (!string.IsNullOrEmpty(email))
            {
                var user = await _userManager.FindByEmailAsync(email);

                if (user != null)
                {
                    // If the user exists but does not have an external login
                    AssociateExistingAccount = "true";
                    Input = new InputModel { Email = email };
                    ProviderDisplayName = info.ProviderDisplayName;
                    ReturnUrl = returnUrl;
                    return Page();
                }
                else
                {
                    // Step #3: If there is no existing account, create a new one
                    Input = new InputModel { Email = email };
                    AssociateExistingAccount = "false";
                    ProviderDisplayName = info.ProviderDisplayName;
                    ReturnUrl = returnUrl;
                    return Page();
                }
            }

            ErrorMessage = "Email claim not provided by external login provider.";
            return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
        }

        public async Task<IActionResult> OnPostConfirmationAsync(string returnUrl = null)
        {
            returnUrl = returnUrl ?? Url.Content("~/");
            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                ErrorMessage = "Error loading external login information during confirmation.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            // The address always comes from the provider. The one in the form can be changed by the visitor.
            string email = ProviderEmail(info);
            if (email == null)
            {
                ErrorMessage = "Email claim not provided by external login provider.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            if (!new GeneralSettings(GetConnectionString()).AllowRegistration)
            {
                ErrorMessage = "Registration is not allowed.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            // A help desk user without a login must not be taken over by a new login with the same name
            if (await _userManager.FindByEmailAsync(email) == null && await IsHelpDeskUserAsync(email))
            {
                ErrorMessage = "An account with this email address already exists. Please contact the help desk.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            if (ModelState.IsValid)
            {
                Input.Email = email;
                ModelState.Remove("Input.Email");
                var user = CreateUser();

                await _userStore.SetUserNameAsync(user, email, CancellationToken.None);
                await _emailStore.SetEmailAsync(user, email, CancellationToken.None);

                var result = await _userManager.CreateAsync(user);

                if (result.Succeeded)
                {
                    result = await _userManager.AddLoginAsync(user, info);

                    if (result.Succeeded)
                    {
                        // Add user to ADefHelpDesk_Users table
                        // Create Account ****************************

                        try
                        {
                            var optionsBuilder = new DbContextOptionsBuilder<ADefHelpDeskContext>();
                            optionsBuilder.UseSqlServer(GetConnectionString());

                            using (var context = new ADefHelpDeskContext(optionsBuilder.Options))
                            {
                                AdefHelpDeskUsers objAdefHelpDeskUsers = new AdefHelpDeskUsers();
                                objAdefHelpDeskUsers.Username = user.Email;
                                objAdefHelpDeskUsers.Email = user.Email;
                                objAdefHelpDeskUsers.FirstName = user.DisplayName ?? "";
                                objAdefHelpDeskUsers.LastName = "";
                                objAdefHelpDeskUsers.Password = ""; // No longer store the password here

                                context.AdefHelpDeskUsers.Add(objAdefHelpDeskUsers);
                                context.SaveChanges();
                            }

                            SecurityLog.Write(GetConnectionString(), SecurityLog.UserCreated, email,
                                $"User {email} registered with {info.ProviderDisplayName} from {HttpContext.Connection.RemoteIpAddress}");

                            // *******************************************
                            await _signInManager.SignInAsync(user, isPersistent: false);
                            return LocalRedirect(returnUrl);
                        }
                        catch (Exception ex)
                        {
                            // Without its help desk user the login must not stay behind
                            await _userManager.DeleteAsync(user);

                            // Return the error
                            ModelState.AddModelError(string.Empty, ex.GetBaseException().Message);
                            AssociateExistingAccount = "blocked";
                            ProviderDisplayName = info.ProviderDisplayName;
                            ReturnUrl = returnUrl;
                            return Page();
                        }
                    }

                    // The provider login could not be added: remove the account again
                    await _userManager.DeleteAsync(user);
                }

                // Step #2: If there's an existing account, ask for password association
                var existingUser = await _userManager.FindByEmailAsync(email);

                if (existingUser != null)
                {
                    if (existingUser.PasswordHash != null)
                    {
                        AssociateExistingAccount = "true";
                        ProviderDisplayName = info.ProviderDisplayName;
                        return Page();
                    }
                }

                foreach (var error in result.Errors)
                {
                    ModelState.AddModelError(string.Empty, error.Description);
                }
            }

            ProviderDisplayName = info.ProviderDisplayName;
            ReturnUrl = returnUrl;
            return Page();
        }

        public async Task<IActionResult> OnPostAssociateLoginAsync(string returnUrl = null)
        {
            returnUrl = returnUrl ?? Url.Content("~/");

            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null)
            {
                ErrorMessage = "Error loading external login information.";
                return RedirectToPage("./Login", new { ReturnUrl = returnUrl });
            }

            // The address always comes from the provider. The one in the form can be changed by the visitor.
            string email = ProviderEmail(info);
            var user = email == null ? null : await _userManager.FindByEmailAsync(email);

            if (user != null && Input.Password != null)
            {
                // Failures count towards the account lockout
                var passwordCheck = await _signInManager.CheckPasswordSignInAsync(user, Input.Password, lockoutOnFailure: true);
                if (passwordCheck.IsLockedOut)
                {
                    SecurityLog.Write(GetConnectionString(), SecurityLog.LoginLockedOut, email,
                        $"Associating a social login refused, account locked: {email} from {HttpContext.Connection.RemoteIpAddress}");
                    return RedirectToPage("./Lockout");
                }

                if (passwordCheck.Succeeded && await IsWaitingForCodeAsync(user.UserName))
                {
                    ModelState.AddModelError(string.Empty, "Please log in with your password and the verification code we emailed to you first.");
                }
                else if (passwordCheck.Succeeded)
                {
                    var result = await _userManager.AddLoginAsync(user, info);
                    if (result.Succeeded)
                    {
                        await _signInManager.SignInAsync(user, isPersistent: false);
                        return LocalRedirect(returnUrl);
                    }

                    foreach (var error in result.Errors)
                    {
                        ModelState.AddModelError(string.Empty, error.Description);
                    }
                }
                else
                {
                    SecurityLog.Write(GetConnectionString(), SecurityLog.LoginFailed, email,
                        $"Failed password when associating a social login: {email} from {HttpContext.Connection.RemoteIpAddress}");
                    ModelState.AddModelError(string.Empty, "Password is incorrect");
                }
            }
            else
            {
                ModelState.AddModelError(string.Empty, "User or password not found.");
            }

            AssociateExistingAccount = "true";
            ProviderDisplayName = info.ProviderDisplayName;
            return Page();
        }

        #region Utility
        private static string ProviderEmail(ExternalLoginInfo info)
        {
            string email = info.Principal.FindFirstValue(ClaimTypes.Email)?.Trim();
            return string.IsNullOrEmpty(email) ? null : email;
        }

        private ADefHelpDeskContext HelpDeskContext() =>
            new(new DbContextOptionsBuilder<ADefHelpDeskContext>().UseSqlServer(GetConnectionString()).Options);

        private async Task<bool> IsHelpDeskUserAsync(string email)
        {
            using var context = HelpDeskContext();
            return await context.AdefHelpDeskUsers.AnyAsync(x => x.Username == email || x.Email == email);
        }

        /// <summary>Verified registration: the emailed code has not been entered yet.</summary>
        private async Task<bool> IsWaitingForCodeAsync(string userName)
        {
            if (!new GeneralSettings(GetConnectionString()).VerifiedRegistration)
            {
                return false;
            }

            using var context = HelpDeskContext();
            return await context.AdefHelpDeskUsers.AnyAsync(x => x.Username == userName && x.VerificationCode != null && x.VerificationCode != "");
        }

        private ApplicationUser CreateUser()
        {
            try
            {
                return Activator.CreateInstance<ApplicationUser>();
            }
            catch
            {
                throw new InvalidOperationException($"Can't create an instance of " +
                    $"'{nameof(ApplicationUser)}'. " +
                    $"Ensure that '{nameof(ApplicationUser)}' is not an abstract class " +
                    $"and has a parameterless constructor, or alternatively " +
                    $"override the external login page in " +
                    $"/Areas/Identity/Pages/Account/ExternalLogin.cshtml");
            }
        }

        private IUserEmailStore<ApplicationUser> GetEmailStore()
        {
            if (!_userManager.SupportsUserEmail)
            {
                throw new NotSupportedException(
                    "The default UI requires a user store with email support.");
            }
            return (IUserEmailStore<ApplicationUser>)_userStore;
        }
        
        private string GetConnectionString()
        {
            // Use this method to make sure we get the latest one
            string strConnectionString = "ERRROR:UNSET-CONECTION-STRING";

            try
            {
                strConnectionString = _configuration["ConnectionStrings:DefaultConnection"];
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