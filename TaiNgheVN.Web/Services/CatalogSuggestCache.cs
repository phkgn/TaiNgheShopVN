using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace TaiNgheVN.Web.Services;

/// <summary>Generation token captured before a catalog suggest cache-miss DB query.</summary>
public readonly record struct CatalogSuggestSnapshot(long Version, CancellationToken Token);

/// <summary>
/// ISSUE-CATALOG-016: SSOT invalidation for both suggest cache layers sharing IMemoryCache
/// (ProductsController.SearchSuggest key "suggest:{keyword}:{limit}" and
/// ProductSuggestionService key "product-suggest:{canonicalQ}").
/// State is scoped per IMemoryCache instance so caches never cross-contaminate.
/// Entries carry a CancellationChangeToken from the generation active when they were written;
/// invalidating cancels the old generation (evicting existing entries) and advances the version.
/// Writers capture the generation before querying the DB and only write via SetIfCurrent, so an
/// in-flight miss that read pre-mutation data can never repopulate the cache after invalidation.
/// </summary>
public static class CatalogSuggestCache
{
    private static readonly ConditionalWeakTable<IMemoryCache, State> States = new();

    private sealed class State
    {
        public readonly object Gate = new();
        public long Version;
        public CancellationTokenSource Cts = new();
    }

    private static State For(IMemoryCache cache) => States.GetValue(cache, _ => new State());

    /// <summary>Chụp generation hiện tại trước khi đọc DB cho một cache-miss.</summary>
    public static CatalogSuggestSnapshot Capture(IMemoryCache cache)
    {
        var state = For(cache);
        lock (state.Gate)
            return new CatalogSuggestSnapshot(state.Version, state.Cts.Token);
    }

    /// <summary>Vô hiệu hóa mọi entry suggest cũ và chặn ghi đè bởi request đang đọc DB dở dang.</summary>
    public static void Invalidate(IMemoryCache? cache)
    {
        if (cache is null) return;
        var state = For(cache);
        CancellationTokenSource old;
        lock (state.Gate)
        {
            state.Version++;
            old = state.Cts;
            state.Cts = new CancellationTokenSource();
        }
        // Hủy ngoài lock để callback eviction của MemoryCache không giữ lock của coordinator.
        // Không Dispose CTS cũ ngay: entry/token cũ có thể còn được tham chiếu trong lúc eviction.
        old.Cancel();
    }

    /// <summary>Tiện ích cho controller: lấy IMemoryCache từ RequestServices (DI singleton) và invalidate.</summary>
    public static void Invalidate(HttpContext? httpContext)
        => Invalidate(httpContext?.RequestServices?.GetService(typeof(IMemoryCache)) as IMemoryCache);

    /// <summary>
    /// Chỉ ghi cache nếu generation chưa đổi kể từ <see cref="Capture"/>; entry gắn token của
    /// generation đó để bị evict tự động khi có invalidation kế tiếp. Giữ nguyên cache key/TTL.
    /// </summary>
    public static bool SetIfCurrent(IMemoryCache cache, CatalogSuggestSnapshot snapshot, string key, object value, TimeSpan ttl)
    {
        var state = For(cache);
        lock (state.Gate)
        {
            if (state.Version != snapshot.Version) return false;
            cache.Set(key, value, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = ttl,
                ExpirationTokens = { new CancellationChangeToken(snapshot.Token) }
            });
            return true;
        }
    }
}
