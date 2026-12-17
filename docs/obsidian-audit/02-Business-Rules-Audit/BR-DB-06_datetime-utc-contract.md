---
id: BR-DB-06
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Edit.cshtml
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/db
  - db/timezone
  - db/datetime
---

# BR-DB-06 — Thời gian lưu UTC và so sánh nhất quán UTC; input người dùng phải chuẩn hóa

## Rule statement
DB lưu UTC (`DateTime.UtcNow`), đọc ra hiển thị qua `ToLocalFromUtc`; mọi input ngày/giờ từ admin (sale window, coupon expiry, banner window) phải được hiểu đúng múi giờ và quy đổi UTC trước khi so sánh với `UtcNow`.

## Source of truth
- `DateTimeExtensions.cs:9-21`: `AsUtc()` coi `Unspecified` là UTC; `ToLocalFromUtc()` đổi sang giờ server (Docker set `Asia/Ho_Chi_Minh` — `Dockerfile:17-18`).
- Ngày nghiệp vụ: `Product.SaleEndDate` (`Product.cs:21, 51-52`), `Coupon.ExpiryDate` (`Coupon.cs`), `Banner.StartDate/EndDate` (`Banner.cs`).

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| `<input type="datetime-local">` (`Views/Products/Edit.cshtml:114`); `<input type="date">` cho coupon expiry (`Coupons/Edit.cshtml:37-38`), banner (`Banners/Edit.cshtml:61,65`) | Gửi wall-clock không offset | `/api/products` trả `saleEndDate` `SpecifyKind(..., Utc)` (`ProductsController.cs:608`) dù DB có thể là local wall | So sánh trực tiếp `SaleEndDate > DateTime.UtcNow` (`Product.cs:51-52`), `coupon.ExpiryDate > DateTime.UtcNow` (`CartController.cs:140, 266, 614`, `CheckoutController.cs:228`), banner (`HomeController.cs:51`) | Lưu TEXT không offset (`SaleEndDate` ví dụ `2026-12-31 00:00:00`) |

Bằng chứng [Verified]:
- Admin form bind `SaleEndDate` dạng local wall (Kind=Unspecified) → `ProductsController.Edit` gán thẳng `existing.SaleEndDate = product.SaleEndDate` (`ProductsController.cs:347`) không `AsUtc()`/`ToUniversalTime()`.
- Hiển thị ngày đặt hàng dùng `ToLocalFromUtc()` (`Areas/Admin/Controllers/OrdersController.cs:213`, `Views/Orders/Index.cshtml:51`), nhưng ExportCsv dùng raw `o.OrderDate.ToString("yyyy-MM-dd HH:mm")` (`Admin/OrdersController.cs:279`) → lệch 7 giờ so với UI.
- DB `TaiNgheVN.Web/TaiNgheVN.db`: `Products.SaleEndDate` lưu `2026-12-31 00:00:00` (Unspecified), nên trong giờ VN sale kéo dài thêm ~7h đầu ngày hôm sau; tương tự coupon expiry/banner date.

## Consistency verdict
**Không nhất quán** — trộn UTC storage/so sánh với local-wall input không chuẩn hóa ([Verified]).

## Gaps/edge cases
- Server chạy UTC (không set TZ) sẽ đổi hành vi hiển thị/so sánh; `ToLocalFromUtc` phụ thuộc TZ server.
- `OrderLog.Timestamp`, `AuditLog.Timestamp`, `ChatMessage.SentAt` ghi `UtcNow` [Verified] — phần ghi log/chat nhất quán; chỉ input admin date/time bị lệch.

## Linked issues
- [[ISSUE-DB-012_local-datetime-vs-utc-comparison]]

## Evidence
`DateTimeExtensions.cs:9-21`, `Product.cs:21, 51-52`, `ProductsController.cs:347, 608`, `Views/Products/Edit.cshtml:114`, `Coupons/Edit.cshtml:37-38`, `Banners/Edit.cshtml:61-65`, `CartController.cs:140, 266, 614`, `CheckoutController.cs:228`, `HomeController.cs:51`, `Admin/OrdersController.cs:213, 279` — [Verified].
