using EasyHMSAPI.Application.Services.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace EasyHMSAPI.Application.Services.Implementations
{
    /// <summary>
    /// The signup token (decision B26). It proves only "this person controls this number", so it is built to be useless anywhere else:
    /// <list type="bullet">
    /// <item>its audience is the login audience plus "/signup", so the API's login validation (ValidateAudience = true, Program.cs) refuses it
    /// on every [Authorize] endpoint;</item>
    /// <item>it carries a "purpose" claim of "signup" and no userId (there is no user yet);</item>
    /// <item>it lives <c>Signup:TokenMinutes</c> minutes (default 60) and is single-use through its id (PendingSignups.TokenId).</item>
    /// </list>
    /// </summary>
    public class SignupTokenService : ISignupTokenService
    {
        public const string Purpose = "signup";
        public const string PurposeClaim = "purpose";
        public const int DefaultMinutes = 60;

        private readonly string _secretKey;
        private readonly string _issuer;
        private readonly string _audience;

        public TimeSpan Lifetime { get; }

        public SignupTokenService(IConfiguration configuration)
        {
            _secretKey = configuration["Jwt:SecretKey"] ?? string.Empty;
            _issuer = configuration["Jwt:Issuer"] ?? string.Empty;
            _audience = (configuration["Jwt:Audience"] ?? string.Empty) + "/signup";
            Lifetime = TimeSpan.FromMinutes(int.TryParse(configuration["Signup:TokenMinutes"], out var m) && m > 0 ? m : DefaultMinutes);
        }

        public string Issue(string mobileNumber, Guid tokenId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secretKey));
            var token = new JwtSecurityToken(
                issuer: _issuer,
                audience: _audience,
                claims: new[]
                {
                    new Claim(PurposeClaim, Purpose),
                    new Claim(ClaimTypes.MobilePhone, mobileNumber),
                    new Claim(JwtRegisteredClaimNames.Jti, tokenId.ToString()),
                },
                expires: DateTime.UtcNow.Add(Lifetime),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        public (string MobileNumber, Guid TokenId)? Validate(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            try
            {
                var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
                var principal = handler.ValidateToken(token, new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = _issuer,
                    ValidAudience = _audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secretKey)),
                    ClockSkew = TimeSpan.FromSeconds(30),
                }, out _);

                if (principal.FindFirst(PurposeClaim)?.Value != Purpose) return null;
                var mobile = principal.FindFirst(ClaimTypes.MobilePhone)?.Value ?? principal.FindFirst("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/mobilephone")?.Value;
                var jti = principal.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;
                if (string.IsNullOrEmpty(mobile) || !Guid.TryParse(jti, out var tokenId)) return null;
                return (mobile, tokenId);
            }
            catch
            {
                return null;
            }
        }
    }
}
