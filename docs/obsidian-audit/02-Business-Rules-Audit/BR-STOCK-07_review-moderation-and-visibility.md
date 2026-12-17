---
id: BR-STOCK-07
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-07 — Duyệt / ẩn / xóa đánh giá & hiển thị storefront

## Rule statement
- Chỉ `Admin` hoặc `Manager` được truy cập `/Admin/Reviews` (xem, tìm kiếm, toggle duyệt, xóa).
- `IsApproved = true` → đánh giá hiển thị trên storefront và được tính vào average/count/breakdown; `IsApproved = false` → chỉ admin thấy (badge "Chờ duyệt").
- Mọi hành động ghi (duyệt/ẩn/xóa) phải có antiforgery bảo vệ.

## Source of truth
`Areas/Admin/Controllers/ReviewsController.cs` (L8-69) + các điểm đọc storefront lọc `IsApproved`. [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Bảng admin hiển thị tất cả review (cả chờ duyệt), badge trạng thái, nút toggle mắt/check và nút xóa có confirm; comment rút gọn 100 ký tự, Razor-encoded. | `Views/Reviews/Index.cshtml:59-107` [Verified] |
| FE | Không có JS nghiệp vụ; form POST kèm antiforgery. | `Views/Reviews/Index.cshtml:91-104` [Verified] |
| API | Không có API moderation. | — [Verified] |
| BE | `Index(search, page)`: lọc theo tên product, `User.FullName`, `Comment`; sort `CreatedDate` desc; pageSize 20; `page` không clamp âm. `ToggleApprove`: `FindAsync` → đảo `IsApproved` → save. `Delete`: `FindAsync` → remove → save. Không ghi `AuditLog`. | `ReviewsController.cs:16-69` [Verified] |
| DB | Review FK user/product cascade (xóa user/product xóa review); không cột audit cho moderation. `AppUser` xóa hàng loạt có cascade review (UsersController). | `AppDbContext.cs:171-179`; `Admin/Controllers/UsersController.cs:287` [Verified] |
| Storefront | `Products/Details`, `QuickView`, `_ProductCard`, `HomeController`, `Home/Index` đều lọc `IsApproved`; `Details` tính Avg/Count/Breakdown từ approved; `Details` render ngày `CreatedDate` thô. | `ProductsController.cs:91-93,123-124,577-580`; `_ProductCard.cshtml:7-9`; `HomeController.cs:36,42`; `Products/Details.cshtml:187-199,468-499` [Verified] |

## Consistency verdict
- **Phân quyền & antiforgery**: `[Authorize(Roles="Admin,Manager")]` trên controller, `[ValidateAntiForgeryToken]` trên cả 2 POST; UI chỉ hiện nút trong khu vực Admin. Nhất quán. [Verified]
- **Lọc approved nhất quán** trên mọi bề mặt storefront đã kiểm tra (Details, QuickView, card, Home, Products Search dùng Reviews nhưng `_ProductCard` lọc `IsApproved`, không có aggregate nào tính cả review chưa duyệt). [Verified]
- **Thiếu AuditLog cho moderation** dù các hành động admin khác (PO, Adjust, đổi giá/stock) đều log. [Verified] → [[ISSUE-STOCK-012_review-moderation-no-auditlog]]
- **Ngày review lệch timezone** giữa storefront và admin. [Verified] → [[ISSUE-STOCK-010_review-date-timezone-drift]]

## Gaps/edge cases
- `Index` không có filter theo trạng thái duyệt (chỉ search text); admin không lọc nhanh "Chờ duyệt". [Verified]
- `page` không clamp `>= 1`: `page = 0/âm` → `Skip` offset âm (SQLite chấp nhận/không rõ; DB khác lỗi). [Unverified/Assumed]
- `ToggleApprove`/`Delete` redirect về `Index` không giữ `search`/`page` hiện tại → mất ngữ cảnh lọc. [Verified]
- Seeder tạo review demo (`IsApproved` theo random 82%) và `EnsureReviewCoverageAsync` gán approved cho đủ sản phẩm; đây là dữ liệu demo không phản ánh moderation thật. [Verified]

## Linked issues
- [[ISSUE-STOCK-012_review-moderation-no-auditlog]]
- [[ISSUE-STOCK-010_review-date-timezone-drift]]

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs:8-69`
- `TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml:26-138`
- `TaiNgheVN.Web/Controllers/ProductsController.cs:91-93,123-124,577-580`
- `TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml:7-9`
- `TaiNgheVN.Web/Controllers/HomeController.cs:36,42`
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:509-633`
