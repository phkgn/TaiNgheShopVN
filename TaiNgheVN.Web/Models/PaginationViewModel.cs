namespace TaiNgheVN.Web.Models;

public sealed class PaginationViewModel
{
    public int CurrentPage { get; init; } = 1;
    public int TotalPages { get; init; } = 1;
    public required Func<int, string> PageUrl { get; init; }
    public string AriaLabel { get; init; } = "Phân trang";
    public string? Summary { get; init; }
    public bool Centered { get; init; }
    public bool Compact { get; init; }

    /// <summary>
    /// Trả về danh sách số trang hiển thị kèm null cho dấu rút gọn (…):
    /// luôn giữ trang đầu, trang cuối và cụm quanh trang hiện tại.
    /// </summary>
    public static List<int?> GetPageItems(int currentPage, int totalPages)
    {
        var result = new List<int?>();
        if (totalPages <= 1) return result;
        if (totalPages <= 7)
        {
            for (int i = 1; i <= totalPages; i++) result.Add(i);
            return result;
        }

        var current = Math.Clamp(currentPage, 1, totalPages);
        var windowStart = current <= 3 ? 2 : Math.Max(2, current - 1);
        var windowEnd = current >= totalPages - 2 ? totalPages - 1 : Math.Min(totalPages - 1, current + 1);

        result.Add(1);
        if (windowStart > 2) result.Add(null);
        for (int p = windowStart; p <= windowEnd; p++) result.Add(p);
        if (windowEnd < totalPages - 1) result.Add(null);
        result.Add(totalPages);
        return result;
    }
}
