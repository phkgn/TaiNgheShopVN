---
id: BR-STOCK-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Models/ProductDetailViewModel.cs
  - TaiNgheVN.Core/Entities/Review.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/OrderItem.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/stock
  - business-rule
---

# BR-STOCK-06 — Gửi đánh giá sản phẩm (điều kiện & dữ liệu)

## Rule statement
- Chỉ user đã đăng nhập và **đã mua sản phẩm** (tồn tại đơn của user có `OrderItem.ProductId == productId` với `Status ∉ {Pending, Cancelled}`) mới được đánh giá.
- Mỗi user chỉ được đánh giá **1 lần / sản phẩm** (`Review(UserId, ProductId)` unique).
- `Rating` bắt buộc `1..5`; `Comment` tối đa 1000 ký tự (optional).
- Đánh giá mới tạo luôn `IsApproved = false` (chờ duyệt) để không hiển thị ngay trên storefront.

## Source of truth
`ProductsController.AddReview` (L132-169) + `ProductsController.Details` (L95-110) + `Core/Entities/Review.cs` (L15-23) + unique index `AppDbContext.Reviews` (L164-180). [Verified]

## Cross-layer matrix

| Layer | Hành vi thực tế | Evidence |
|---|---|---|
| UI | Form chỉ hiện khi đã đăng nhập và `Model.UserCanReview`; sao chọn 1..5 (mặc định 5); textarea `maxlength="1000"`; thông báo lỗi khi chưa mua / đã đánh giá (ẩn form). | `Views/Products/Details.cshtml:432-466,452` [Verified] |
| FE | JS star rating ghi hidden `rating` (1..5); không validate độ dài/sản phẩm phía client ngoài `maxlength`. | `Views/Products/Details.cshtml:791-821` [Verified] |
| API | Không có endpoint review trong API. | — [Verified] |
| BE | `AddReview`: `[HttpPost, ValidateAntiForgeryToken, Authorize]`; bind primitive `productId, rating, comment`; check `existing` (any Review user+product) → lỗi; check `purchased` cùng predicate với `Details` → lỗi; check `rating < 1 || rating > 5` → lỗi; `Comment = comment?.Trim()` **không check độ dài**, **không check product tồn tại**; set `IsApproved = false`; `SaveChanges` không try/catch. | `ProductsController.cs:132-169,101-105,143` [Verified] |
| DB | `Review.Comment` `HasMaxLength(1000)` trên SQLite (không enforce độ dài khi insert); `Rating` int không CHECK; unique index `(UserId, ProductId)`; FK `ProductId` cascade, FK `UserId` cascade; `IsApproved` default CLR `true` nhưng DB không có default. | `AppDbContext.cs:165-180`; `Migrations/20260208200952_InitFull.cs:391-405,624-627`; `Review.cs:15-23` [Verified] |
| Storefront | `Details` chỉ lấy `approvedReviews` cho list, average, breakdown; `_QuickView`/`_ProductCard`/`HomeController` cũng lọc `IsApproved`. | `ProductsController.cs:91-93,123-124,577-580`; `_ProductCard.cshtml:7-9`; `HomeController.cs:36,42` [Verified] |

## Consistency verdict
- **Điều kiện mua & duplicate (happy path) nhất quán UI ↔ BE**: cùng predicate mua hàng ở `Details` và `AddReview`; UI ẩn form khi đã có review (kể cả pending). [Verified]
- **XSS/HTML encoding nhất quán an toàn**: `@review.Comment` và admin list đều Razor-encode; không có `Html.Raw` trên comment; `HtmlSanitizer` chỉ dùng cho `Product.Description`. [Verified]
- **Thiếu validate server-side độ dài comment** (chỉ dựa attribute entity + `maxlength` client; SQLite không enforce) → lưu comment > 1000. [Verified] → [[ISSUE-STOCK-007_addreview-comment-length-unbounded]]
- **Race duplicate không được bắt** → unique index ném `DbUpdateException` → HTTP 500. [Verified] → [[ISSUE-STOCK-008_addreview-duplicate-race-500]]
- **Không kiểm tra product tồn tại** → productId rác gây FK violation 500. [Verified] → [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]]
- **Lệch timezone ngày hiển thị**: storefront in `CreatedDate` thô (UTC), admin dùng `ToLocalFromUtc()`. [Verified] → [[ISSUE-STOCK-010_review-date-timezone-drift]]

## Gaps/edge cases
- `Review.IsApproved` mặc định CLR `= true`: bất kỳ code tạo `Review` mới nào quên set sẽ auto-approved; `AddReview` set false thủ công và seeder set đủ, nhưng default này là bẫy. [Verified]
- Predicate "đã mua" dùng `!= Pending && != Cancelled` nên bao gồm `Confirmed/Processing/Shipped/Delivered` — hợp lý với comment "Confirmed trở đi"; đơn đã đổi trả vẫn giữ `Delivered` nên user vẫn được đánh giá. [Verified]
- Không có rate-limit riêng cho `AddReview`; không có test tự động nào cho review (grep `TaiNgheVN.Tests` không có `Review`). [Verified]
- `comment` chỉ whitespace → `Trim()` thành `""` (không null) vẫn lưu; `Details` coi `!IsNullOrEmpty` nên có thể render `<p></p>`. [Verified]

## Linked issues
- [[ISSUE-STOCK-007_addreview-comment-length-unbounded]]
- [[ISSUE-STOCK-008_addreview-duplicate-race-500]]
- [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]]
- [[ISSUE-STOCK-010_review-date-timezone-drift]]

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:80-169`
- `TaiNgheVN.Web/Views/Products/Details.cshtml:432-499`
- `TaiNgheVN.Web/Models/ProductDetailViewModel.cs:8-13`
- `TaiNgheVN.Core/Entities/Review.cs:5-24`
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:164-180`
- `TaiNgheVN.Infrastructure/Migrations/20260208200952_InitFull.cs:391-405,624-627`
