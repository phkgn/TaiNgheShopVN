using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;

namespace TaiNgheVN.Web.Areas.Admin.Models;

public sealed class ReturnDetailsViewModel
{
    public required ReturnRequest Request { get; init; }
    public required ReturnRefundPreview Preview { get; init; }
    public bool CanComplete { get; init; }
    public int PointsCollected { get; init; }
    public int PointsDebtAdded { get; init; }

    public long TotalRefund => Request.Status switch
    {
        ReturnStatus.Pending => Preview.TotalRefund,
        ReturnStatus.Approved or ReturnStatus.Completed => Request.RefundAmount,
        _ => 0
    };

    public string TotalRefundLabel => Request.Status switch
    {
        ReturnStatus.Completed => "Tổng đã hoàn (không gồm phí ship)",
        ReturnStatus.Approved => "Tổng dự kiến hoàn (đã duyệt, chờ hoàn tất)",
        ReturnStatus.Rejected => "Không hoàn tiền (yêu cầu đã từ chối)",
        _ => "Tổng hoàn dự tính (đã trừ giảm giá, không gồm phí ship)"
    };
}
