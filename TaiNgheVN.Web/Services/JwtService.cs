using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace TaiNgheVN.Web.Services;

/// <summary>Phát hành JWT cho mobile. Key bắt buộc ≥32 ký tự (env Jwt__Key khi deploy).</summary>
public class JwtService
{
    private readonly IConfiguration _config;
    private readonly bool _enabled;

    public JwtService(IConfiguration config)
    {
        _config = config;
        _enabled = !string.IsNullOrEmpty(Key) && Key.Length >= 32;
    }

    public const int DefaultExpireMinutes = 1440;
    public const string NotConfiguredMessage = "JWT chưa cấu hình (thiếu Jwt:Key ≥ 32 ký tự).";
    /// <summary>
    /// Claim carrying the Identity SecurityStamp at token-issue time. Every Bearer request
    /// compares it against the current store value so logout / lockout / role / password /
    /// 2FA changes revoke already-issued tokens (ISSUE-AUTH-004).
    /// </summary>
    public const string SecurityStampClaim = "sst";

    public bool IsEnabled => _enabled;
    public string Key => _config["Jwt:Key"] ?? "";
    public string Issuer => _config["Jwt:Issuer"] ?? "TaiNgheVN";
    public string Audience => _config["Jwt:Audience"] ?? "TaiNgheVN-Mobile";
    public int ExpireMinutes
    {
        get
        {
            var configured = _config.GetValue("Jwt:ExpireMinutes", DefaultExpireMinutes);
            return configured > 0 ? configured : DefaultExpireMinutes;
        }
    }

    public SymmetricSecurityKey SecurityKey => new(Encoding.UTF8.GetBytes(Key));

    public string CreateToken(string userId, string email, IList<string> roles, string? securityStamp = null)
    {
        if (!_enabled)
            throw new InvalidOperationException("JWT is not configured (Jwt:Key must be at least 32 characters).");
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(JwtRegisteredClaimNames.Email, email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        if (!string.IsNullOrEmpty(securityStamp))
            claims.Add(new Claim(SecurityStampClaim, securityStamp));
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var creds = new SigningCredentials(SecurityKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(Issuer, Audience, claims,
            expires: DateTime.UtcNow.AddMinutes(ExpireMinutes), signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
