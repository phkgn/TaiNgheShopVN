namespace TaiNgheVN.Web.Areas.Admin;

/// <summary>
/// Shared pagination normalization for admin list screens (ISSUE-DB-020).
/// Clamps the requested page into [1, max(1, totalPages)] before Skip/Take so
/// page=0/-1/999 never produces a negative offset, an out-of-range page, or
/// bogus "page 0 / 0" metadata.
/// </summary>
public readonly record struct AdminPagination
{
    public int Page { get; }
    public int PageSize { get; }
    public int TotalCount { get; }
    public int TotalPages { get; }

    private AdminPagination(int page, int pageSize, int totalCount, int totalPages)
    {
        Page = page;
        PageSize = pageSize;
        TotalCount = totalCount;
        TotalPages = totalPages;
    }

    /// <summary>Number of rows to skip for the clamped page.</summary>
    public int Skip => (Page - 1) * PageSize;

    public static AdminPagination Create(int requestedPage, int totalCount, int pageSize)
    {
        if (pageSize < 1)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be >= 1.");
        if (totalCount < 0)
            throw new ArgumentOutOfRangeException(nameof(totalCount), "Total count must be >= 0.");

        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
        var page = Math.Max(1, Math.Min(requestedPage, totalPages));
        return new AdminPagination(page, pageSize, totalCount, totalPages);
    }
}
