using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Centralized security guards used by HTTP middleware (Stealth Admin 404 + Zero Stack Trace JSON detection).
/// Kept pure and static so unit & integration tests can verify every edge case directly.
/// </summary>
public static class SecurityGuards
{
    public static bool IsJsonOrAjaxRequest(HttpRequest req) =>
        req.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
        || req.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase)
        || string.Equals(req.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
        || req.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase)
        || req.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Stealth Admin (Anti-Route-Enumeration):
    /// Trả true nếu request vào vùng quản trị (/Admin/*, /hubs/admin, /Products/Create|Edit|Delete)
    /// nhưng người gọi chưa đăng nhập hoặc không đủ quyền — middleware sẽ trả thẳng 404 Not Found
    /// thay vì 302 Login / 403 AccessDenied để không lộ route thật.
    /// </summary>
    public static bool ShouldStealthHideAs404(PathString path, ClaimsPrincipal? user)
    {
        var isAuth = user?.Identity?.IsAuthenticated == true;
        var isAdmin = isAuth && user!.IsInRole("Admin");
        var isStaff = isAdmin || (isAuth && user!.IsInRole("Manager"));

        // /Admin/Users* chỉ dành riêng cho Admin (kể cả Manager cũng không thấy)
        if (path.StartsWithSegments("/Admin/Users", StringComparison.OrdinalIgnoreCase))
            return !isAdmin;

        // Toàn bộ /Admin*, /hubs/admin, và các route CRUD sản phẩm chỉ dành cho Admin/Manager
        if (path.StartsWithSegments("/Admin", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/hubs/admin", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Products/Create", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Products/Edit", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Products/Delete", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Products/DeleteGalleryImage", StringComparison.OrdinalIgnoreCase))
        {
            return !isStaff;
        }

        // /Orders hoặc /Orders/Index chỉ dành cho Admin/Manager (/Orders/Details/{id} vẫn mở cho user đã login)
        if (path.Equals("/Orders", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/Orders/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Orders/Index", StringComparison.OrdinalIgnoreCase))
        {
            return !isStaff;
        }

        return false;
    }
}
