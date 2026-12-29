using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Services.Ai;

public enum AiEffectiveRole
{
    Customer = 0,
    Manager = 1,
    Admin = 2
}

public sealed record AiRoleResolution(
    bool IsAllowed,
    AiEffectiveRole? Role,
    string? UserId,
    string? ErrorMessage)
{
    public bool IsForbidden => !IsAllowed;

    public int StatusCode => IsAllowed ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden;

    public static AiRoleResolution Allowed(string userId, AiEffectiveRole role)
        => new(true, role, userId, null);

    public static AiRoleResolution Forbidden(string? userId, string message)
        => new(false, null, userId, string.IsNullOrWhiteSpace(message) ? "forbidden" : message);
}

public interface IAiRoleResolver
{
    Task<AiRoleResolution> ResolveAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken = default);
}

/// <summary>
/// Xác định quyền hiệu lực cho trợ lý AI từ dữ liệu người dùng trong DB (fail-closed):
/// chọn đúng 1 quyền cao nhất theo thứ tự Admin &gt; Manager &gt; Customer.
/// Tài khoản bị khóa, không tồn tại hoặc không có role hợp lệ đều bị từ chối (403).
/// </summary>
public sealed class AiRoleResolver : IAiRoleResolver
{
    public const string AdminRoleName = "Admin";
    public const string ManagerRoleName = "Manager";
    public const string CustomerRoleName = "Customer";

    private readonly UserManager<AppUser> _userManager;
    private readonly ILogger<AiRoleResolver>? _logger;

    public AiRoleResolver(UserManager<AppUser> userManager, ILogger<AiRoleResolver>? logger = null)
    {
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _logger = logger;
    }

    public async Task<AiRoleResolution> ResolveAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var userId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(userId))
            userId = principal?.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger?.LogDebug("AI role resolution denied: missing user id claim.");
            return AiRoleResolution.Forbidden(null, "Thiếu thông tin người dùng đăng nhập.");
        }

        return await ResolveAsync(userId, cancellationToken);
    }

    public async Task<AiRoleResolution> ResolveAsync(string? userId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var candidateId = userId?.Trim();
        if (string.IsNullOrWhiteSpace(candidateId))
        {
            _logger?.LogDebug("AI role resolution denied: blank user id.");
            return AiRoleResolution.Forbidden(null, "Thiếu thông tin người dùng đăng nhập.");
        }

        var user = await _userManager.FindByIdAsync(candidateId);
        cancellationToken.ThrowIfCancellationRequested();

        if (user is null)
        {
            _logger?.LogDebug("AI role resolution denied: user not found.");
            return AiRoleResolution.Forbidden(candidateId, "Không tìm thấy tài khoản.");
        }

        if (await _userManager.IsLockedOutAsync(user))
        {
            _logger?.LogDebug("AI role resolution denied: user is locked out.");
            return AiRoleResolution.Forbidden(user.Id, "Tài khoản đang bị khóa.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var roles = await _userManager.GetRolesAsync(user);

        AiEffectiveRole? highestRole = null;
        if (roles is not null)
        {
            foreach (var roleName in roles)
            {
                var mapped = MapRole(roleName);
                if (mapped is null)
                    continue;

                if (highestRole is null || mapped.Value > highestRole.Value)
                    highestRole = mapped.Value;
            }
        }

        if (highestRole is null)
        {
            _logger?.LogDebug("AI role resolution denied: no valid role.");
            return AiRoleResolution.Forbidden(user.Id, "Tài khoản không có quyền sử dụng trợ lý AI.");
        }

        return AiRoleResolution.Allowed(user.Id, highestRole.Value);
    }

    private static AiEffectiveRole? MapRole(string? roleName)
    {
        if (string.IsNullOrWhiteSpace(roleName))
            return null;

        var normalized = roleName.Trim();
        if (string.Equals(normalized, AdminRoleName, StringComparison.OrdinalIgnoreCase))
            return AiEffectiveRole.Admin;
        if (string.Equals(normalized, ManagerRoleName, StringComparison.OrdinalIgnoreCase))
            return AiEffectiveRole.Manager;
        if (string.Equals(normalized, CustomerRoleName, StringComparison.OrdinalIgnoreCase))
            return AiEffectiveRole.Customer;
        return null;
    }
}
