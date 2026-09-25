namespace TaiNgheVN.Core.Models;

/// <summary>
/// A helper class for paginated lists with metadata.
/// </summary>
public class PaginatedList<T> : List<T>
{
    public int PageIndex { get; }
    public int TotalPages { get; }
    public int TotalCount { get; }
    public int PageSize { get; }

    public PaginatedList(IEnumerable<T> items, int count, int pageIndex, int pageSize)
    {
        PageIndex = pageIndex;
        TotalCount = count;
        PageSize = pageSize;
        TotalPages = (int)Math.Ceiling(count / (double)pageSize);
        AddRange(items);
    }

    public bool HasPreviousPage => PageIndex > 1;
    public bool HasNextPage => PageIndex < TotalPages;

    /// <summary>
    /// Creates a PaginatedList from pre-fetched items and a known total count.
    /// </summary>
    public static PaginatedList<T> Create(IEnumerable<T> items, int totalCount, int pageIndex, int pageSize)
        => new(items, totalCount, pageIndex, pageSize);
}
