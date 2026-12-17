using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Models;

public class HomeViewModel
{
    public IEnumerable<Product> FeaturedProducts { get; set; } = [];
    public IEnumerable<Product> SaleProducts { get; set; } = [];
    public IEnumerable<Banner> Banners { get; set; } = [];
    public IEnumerable<Category> Categories { get; set; } = [];

    /// <summary>
    /// Only allow root-relative paths ("/...") and absolute http(s) URLs for banner links.
    /// Rejects javascript:, data:, protocol-relative "//host" and control characters.
    /// </summary>
    public static string? SafeBannerLink(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;

        var url = rawUrl.Trim();
        if (url.Any(char.IsControl)) return null;

        if (url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\')))
            return url;

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return url;
        }

        return null;
    }
}
