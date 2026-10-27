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

    public bool IsEnabled => _enabled;
    public string Key => _config["Jwt:Key"] ?? "";
    public string Issuer => _config["Jwt:Issuer"] ?? "TaiNgheVN";
    public string Audience => _config["Jwt:Audience"] ?? "TaiNgheVN-Mobile";
    public int ExpireMinutes => _config.GetValue("Jwt:ExpireMinutes", 1440);

    public SymmetricSecurityKey SecurityKey => new(Encoding.UTF8.GetBytes(Key));

    public string CreateToken(string userId, string email, IList<string> roles)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(JwtRegisteredClaimNames.Email, email),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var creds = new SigningCredentials(SecurityKey, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(Issuer, Audience, claims,
            expires: DateTime.UtcNow.AddMinutes(ExpireMinutes), signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
