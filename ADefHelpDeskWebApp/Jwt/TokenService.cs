#pragma warning disable 1591
using ADefHelpDeskWebApp.Classes;
using ADefHelpDeskWebApp.Controllers.InternalApi;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;

namespace ADefHelpDeskWebApp.Jwt
{
    public class TokenService
    {
        public const string Issuer = "ADefHelpDesk";
        public const string Audience = "ADefHelpDesk.Api";

        private IConfiguration _configuration { get; set; }

        public TokenService(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public async Task<string> GetToken(ApiSecurityDTO paramApiSecurityDTO)
        {
            SecurityTokenDescriptor tokenDescriptor = await GetTokenDescriptor(paramApiSecurityDTO);

            var tokenHandler = new JwtSecurityTokenHandler();
            SecurityToken securityToken = tokenHandler.CreateToken(tokenDescriptor);
            string token = tokenHandler.WriteToken(securityToken);

            return token;
        }

        private async Task<SecurityTokenDescriptor> GetTokenDescriptor(ApiSecurityDTO paramApiSecurityDTO)
        {
            const int expiringHours = 1;

            byte[] securityKey = await Task.Run(() => Encoding.UTF8.GetBytes(ApiSecurityController.GetAPIEncryptionKeyKey(GetConnectionString())));
            var symmetricSecurityKey = new SymmetricSecurityKey(securityKey);

            ClaimsIdentity claimsIdentity = new ClaimsIdentity(new[]
            {
                new Claim("Username", paramApiSecurityDTO.username ?? string.Empty),
                new Claim("Id", paramApiSecurityDTO.id.ToString()),
                new Claim("ContactName", paramApiSecurityDTO.contactName ?? string.Empty),
                new Claim("ContactCompany", paramApiSecurityDTO.contactCompany ?? string.Empty),
                new Claim("IsActive", paramApiSecurityDTO.isActive.ToString()),
            });

            // Add permissions
            foreach(var permission in paramApiSecurityDTO.permissions)
            {
                var NewClaim = new Claim(permission.permissionLabel, permission.isEnabled.ToString());
                claimsIdentity.AddClaim(NewClaim);
            }

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddHours(expiringHours),
                SigningCredentials = new SigningCredentials(symmetricSecurityKey, SecurityAlgorithms.HmacSha256Signature),
                Subject = claimsIdentity
            };

            return tokenDescriptor;
        }

        // Utility

        #region private string GetConnectionString()
        private string GetConnectionString()
        {
            // Use this method to make sure we get the latest one
            string strConnectionString = "ERRROR:UNSET-CONNECTION-STRING";

            try
            {
                strConnectionString = _configuration.GetConnectionString("DefaultConnection");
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