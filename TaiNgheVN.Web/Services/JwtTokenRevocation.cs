using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// ISSUE-AUTH-004: JWT revocation check.
/// Every token issued by <see cref="JwtService"/> embeds the user's Identity SecurityStamp
/// ("sst"). Bearer validation re-reads the user and rejects the token when the account is
/// missing/deleted, the stamp no longer matches (logout, password change/reset, role change,
/// lock, 2FA/recovery changes), or the account is currently locked out. Tokens without a
/// stamp claim (pre-fix / legacy tokens) are rejected fail-closed.
/// </summary>
public static class JwtTokenRevocation
{
    public static async Task ValidateAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var userId = principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                     ?? principal?.FindFirstValue("sub");
        var tokenStamp = principal?.FindFirstValue(JwtService.SecurityStampClaim);

        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tokenStamp))
        {
            context.Fail("JWT missing user identity or security stamp.");
            return;
        }

        var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<AppUser>>();
        var user = await users.FindByIdAsync(userId);
        if (user is null
            || string.IsNullOrEmpty(user.SecurityStamp)
            || !string.Equals(user.SecurityStamp, tokenStamp, StringComparison.Ordinal))
        {
            context.Fail("JWT revoked because the account or its credentials changed.");
            return;
        }

        if (user.LockoutEnd.HasValue && user.LockoutEnd.Value > DateTimeOffset.UtcNow)
        {
            context.Fail("JWT revoked because the account is locked.");
            return;
        }
    }
}
