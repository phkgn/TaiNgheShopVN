using Microsoft.Extensions.Caching.Memory;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Shared cache key and invalidation for the storefront home page snapshot.
/// HomeController and admin content controllers must use the same key.
/// </summary>
public static class HomeCache
{
    public const string IndexKey = "home:index:v1";

    public static void Invalidate(IMemoryCache cache) => cache.Remove(IndexKey);
}
