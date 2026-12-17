using System.Security.Claims;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Single source of truth for the RMA authorization matrix (BR-ADMIN-10):
/// staff (Admin + Manager) may view/approve/reject returns, while closing a return
/// (Complete) is an Admin-only privileged action. Used by both controller
/// authorization attributes and the Admin Details view so UI and server agree.
/// </summary>
public static class ReturnRolePolicy
{
    public const string AdminRole = "Admin";
    public const string ManagerRole = "Manager";
    public const string StaffRoles = AdminRole + "," + ManagerRole;
    public const string CompleteRoles = AdminRole;

    public static bool CanComplete(ClaimsPrincipal user) => user.IsInRole(AdminRole);
}
