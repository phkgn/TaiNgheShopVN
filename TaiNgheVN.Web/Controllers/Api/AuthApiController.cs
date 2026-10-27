using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers.Api;

[ApiController]
[Route("api/auth")]
public class AuthApiController : ControllerBase
{
    private readonly SignInManager<AppUser> _signIn;
    private readonly UserManager<AppUser> _users;
    private readonly JwtService _jwt;

    public AuthApiController(SignInManager<AppUser> signIn, UserManager<AppUser> users, JwtService jwt)
    {
        _signIn = signIn; _users = users; _jwt = jwt;
    }

    public record TokenRequest([Required] string Email, [Required] string Password);

    /// <summary>Đăng nhập lấy JWT cho mobile.</summary>
    [HttpPost("token")]
    public async Task<IActionResult> Token([FromBody] TokenRequest req)
    {
        if (!_jwt.IsEnabled)
            return StatusCode(503, new { message = "JWT chưa cấu hình (thiếu Jwt:Key ≥ 32 ký tự)." });
        var user = await _users.FindByEmailAsync(req.Email);
        if (user is null) return Unauthorized(new { message = "Email hoặc mật khẩu không đúng." });
        if (await _users.IsLockedOutAsync(user)) return Unauthorized(new { message = "Tài khoản đang bị khóa." });
        var check = await _signIn.CheckPasswordSignInAsync(user, req.Password, lockoutOnFailure: true);
        if (!check.Succeeded) return Unauthorized(new { message = "Email hoặc mật khẩu không đúng." });
        if (await _users.GetTwoFactorEnabledAsync(user))
            return Unauthorized(new { message = "Tài khoản bật 2FA — hãy tắt 2FA hoặc đăng nhập web.", requiresTwoFactor = true });
        var roles = await _users.GetRolesAsync(user);
        return Ok(new
        {
            token = _jwt.CreateToken(user.Id, user.Email!, roles),
            expiresInMinutes = _jwt.ExpireMinutes,
            user = new { user.Email, user.FullName, roles }
        });
    }
}
