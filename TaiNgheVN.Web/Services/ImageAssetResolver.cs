using Microsoft.AspNetCore.Hosting;

namespace TaiNgheVN.Web.Services;

public static class ImageAssetResolver
{
    public static bool IsAvailable(IWebHostEnvironment env, string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
            return false;

        var trimmed = imageUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

        var relative = trimmed.StartsWith("~/", StringComparison.Ordinal)
            ? trimmed[2..]
            : trimmed.TrimStart('/');
        relative = relative.Split('?', '#')[0].Replace('\\', '/');
        if (relative.Length == 0 || relative.Contains("..", StringComparison.Ordinal))
            return false;

        return env.WebRootFileProvider.GetFileInfo(relative).Exists;
    }
}
