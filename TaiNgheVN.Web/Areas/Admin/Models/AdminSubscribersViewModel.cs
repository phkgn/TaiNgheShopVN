using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Web.Areas.Admin.Models;

/// <summary>
/// View model cho danh sách subscriber admin.
/// - TotalCount/ActiveCount: số liệu toàn cục lấy từ DB (khớp Dashboard.TotalSubscribers).
/// - MatchingCount/MatchingActiveCount: phạm vi sau bộ lọc tìm kiếm hiện tại
///   (MatchingActiveCount chính là số dòng ExportCsv(q) sẽ xuất).
/// - Subscribers/Page/TotalPages: trang hiện tại trên tập đã lọc.
/// </summary>
public class AdminSubscribersViewModel
{
    public List<Subscriber> Subscribers { get; set; } = new();
    public int TotalCount { get; set; }
    public int ActiveCount { get; set; }
    public int InactiveCount => Math.Max(0, TotalCount - ActiveCount);
    public int MatchingCount { get; set; }
    public int MatchingActiveCount { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; }
    public int TotalPages { get; set; } = 1;
    public string? Query { get; set; }
    public bool HasFilter => !string.IsNullOrWhiteSpace(Query);
}
