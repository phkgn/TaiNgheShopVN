---
id: ISSUE-STOCK-010
type: issue
severity: Low
status: audited
source_files:
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml
  - TaiNgheVN.Core/Entities/Review.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/stock
  - issue
  - timezone
  - drift
---

# ISSUE-STOCK-010 — Ngày đánh giá lệch timezone: storefront in `CreatedDate` UTC thô, admin dùng `ToLocalFromUtc()`

## Summary
`Review.CreatedDate` lưu UTC (`DateTime.UtcNow`). Trang admin moderation hiển thị đúng giờ địa phương qua `ToLocalFromUtc()`, nhưng trang chi tiết sản phẩm in trực tiếp `review.CreatedDate.ToString("dd/MM/yyyy")` → lệch ngày so với admin cho các review tạo trong khoảng 00:00–07:00 giờ Việt Nam (UTC+7). [Verified]

## Severity rationale
Low: chỉ sai ngày hiển thị (không ảnh hưởng lưu trữ/luật nghiệp vụ), nhưng gây mâu thuẫn hiển thị giữa 2 màn hình cùng dùng chung entity và dễ nhân rộng nếu copy pattern. [Verified]

## Evidence
- `TaiNgheVN.Core/Entities/Review.cs:21`: `public DateTime CreatedDate { get; set; } = DateTime.UtcNow;`
- `TaiNgheVN.Web/Views/Products/Details.cshtml:490`: `<span class="review-item__date">@review.CreatedDate.ToString("dd/MM/yyyy")</span>` — không convert local.
- `TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml:78`: `@r.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy HH:mm")` — convert local đúng convention.
- Convention toàn repo: `DateTimeExtensions.ToLocalFromUtc()` (`TaiNgheVN.Core/Utils/DateTimeExtensions.cs`), được dùng ở Inventory/Orders/Dashboard (`Views/Inventory/Index.cshtml:191`, `Views/Dashboard/Index.cshtml:277`, ...). [Verified]
- `ProductsController.AddReview` không set `CreatedDate` → dùng default `DateTime.UtcNow` (`ProductsController.cs:155-163`). [Verified]

## Expected vs Actual
- **Expected**: Ngày hiển thị trên storefront và admin cùng convert từ UTC sang giờ địa phương (hoặc cùng format theo một helper).
- **Actual**: Review tạo lúc 00:30 ngày 17/12 giờ VN (17:30 UTC ngày 16/12) → storefront hiển thị "16/12/2026", admin hiển thị "17/12/2026 00:30".

## Failure scenario & impact
- Khách/CSKH đối chiếu ngày đánh giá giữa storefront và admin thấy lệch 1 ngày; báo cáo/ticket khiếu nại về thời điểm review khó xác minh.
- Nếu dữ liệu review demo seed bằng `OrderDate` UTC cũng gặp hiện tượng tương tự.

## Drift dimension
Cross-layer contract drift (UI storefront vs UI admin vs lưu trữ UTC) + timezone edge case.

## Recommended fix
- Đổi `Details.cshtml:490` thành `@review.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy")` (thêm `@using TaiNgheVN.Core`/namespace tương ứng nếu cần, như các view khác đang dùng).
- Rà soát các chỗ hiển thị ngày review/ngày khác chưa qua `ToLocalFromUtc()` (grep `CreatedDate.ToString|OrderDate.ToString` trong Views).

## Verification steps
1. Seed/tạo review có `CreatedDate = new DateTime(2026,12,16,17,30,0, DateTimeKind.Utc)` (tương đương 00:30 17/12 giờ VN, cấu hình TZ Asia/Ho_Chi_Minh).
2. Mở `/Products/Details/{id}` → ngày hiển thị 17/12/2026, khớp `/Admin/Reviews`.

## Links
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[BR-STOCK-07_review-moderation-and-visibility]]
