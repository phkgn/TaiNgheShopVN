using Microsoft.AspNetCore.Mvc;

namespace TaiNgheVN.Web.Services;

/// <summary>Helper chống open redirect cho RedirectBack / returnUrl.</summary>
public static class ControllerUrlHelpers
{
    /// <summary>
    /// Quay lại trang trước nếu Referer là cùng host (hoặc đường dẫn nội bộ).
    /// Không bao giờ redirect ra host khác; Referer lỗi định dạng không gây 500.
    /// </summary>
    public static IActionResult SafeRedirectBack(this Controller controller, string fallbackAction, string fallbackController)
    {
        var referer = controller.Request.Headers.Referer.ToString();
        if (!string.IsNullOrWhiteSpace(referer))
        {
            if (Uri.TryCreate(referer, UriKind.Absolute, out var uri))
            {
                var expectedPort = controller.Request.Host.Port ?? (controller.Request.IsHttps ? 443 : 80);
                var sameHost = string.Equals(uri.Host, controller.Request.Host.Host, StringComparison.OrdinalIgnoreCase)
                    && uri.Port == expectedPort
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
                if (sameHost)
                {
                    var local = uri.PathAndQuery;
                    if (controller.Url.IsLocalUrl(local))
                        return controller.Redirect(local);
                }
            }
            else if (referer.StartsWith('/') && !referer.StartsWith("//", StringComparison.Ordinal) && controller.Url.IsLocalUrl(referer))
            {
                return controller.Redirect(referer);
            }
        }
        return controller.RedirectToAction(fallbackAction, fallbackController);
    }

    /// <summary>
    /// Chuẩn hóa URL quay lại: chỉ chấp nhận đường dẫn nội bộ hoặc URL tuyệt đối cùng host.
    /// Trả về path+query nội bộ, hoặc null nếu không an toàn.
    /// </summary>
    public static string? SafeLocalReturnUrl(this Controller controller, string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var expectedPort = controller.Request.Host.Port ?? (controller.Request.IsHttps ? 443 : 80);
            var sameHost = string.Equals(uri.Host, controller.Request.Host.Host, StringComparison.OrdinalIgnoreCase)
                && uri.Port == expectedPort
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            if (!sameHost) return null;
            return controller.Url.IsLocalUrl(uri.PathAndQuery) ? uri.PathAndQuery : null;
        }
        return controller.Url.IsLocalUrl(url) ? url : null;
    }
}
