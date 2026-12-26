#nullable enable
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.NextGen.Mcp
{
    /// <summary>Authentication scheme "McpToken": Authorization: Bearer adhd_...</summary>
    public sealed class McpTokenAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "McpToken";
        public const string UserIdClaim = "adhd_user_id";
        public const string ScopeClaim = "adhd_mcp_scope";
        public const string TokenIdClaim = "adhd_mcp_token_id";

        private readonly McpTokenService _tokens;

        public McpTokenAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, McpTokenService tokens)
            : base(options, logger, encoder)
        {
            _tokens = tokens;
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string header = Request.Headers.Authorization.ToString();

            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return AuthenticateResult.NoResult();
            }

            var identity = await _tokens.ValidateAsync(header.Substring(7).Trim(), Context.RequestAborted);

            if (identity == null)
            {
                return AuthenticateResult.Fail("The access token is missing, expired or revoked.");
            }

            var claims = new[]
            {
                new Claim(UserIdClaim, identity.UserId.ToString(CultureInfo.InvariantCulture)),
                new Claim(ScopeClaim, identity.Scope),
                new Claim(TokenIdClaim, identity.TokenId.ToString(CultureInfo.InvariantCulture)),
            };

            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
        }
    }
}
