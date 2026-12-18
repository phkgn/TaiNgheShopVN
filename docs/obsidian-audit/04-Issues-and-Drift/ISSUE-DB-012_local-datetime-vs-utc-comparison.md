---
id: ISSUE-DB-012
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/db
  - db/timezone
  - db/datetime
---

# ISSUE-DB-012 — Input ngày/giờ local (Unspecified) bị so sánh trực tiếp với `UtcNow`

## Summary
Form admin nhập `SaleEndDate` bằng `datetime-local` và `ExpiryDate`/`StartDate`/`EndDate` bằng `date`; model binder tạo `DateTime` Kind=Unspecified (wall-clock local). Controller lưu nguyên vào DB và các so sánh (`SaleEndDate > DateTime.UtcNow`, `coupon.ExpiryDate > DateTime.UtcNow`, banner window) coi giá trị đó là UTC. Trên server VN (UTC+7) cửa sổ sale/coupon/banner bị lệch ~7 giờ; ExportCsv xuất raw UTC khác UI local.

## Severity rationale
Medium: sai thời điểm hết hạn sale/coupon/banner (kinh doanh/giá), và báo cáo CSV lệch giờ; không gây crash hay mất dữ liệu nhưng ảnh hưởng quyết định giá/khuyến mãi.

## Evidence
- `Views/Products/Edit.cshtml:113-114` `datetime-local` bind `SaleEndDate` (asp-format không kèm offset/timezone) — [Verified].
- `ProductsController.cs:347` gán `existing.SaleEndDate = product.SaleEndDate` không convert; `Product.cs:51-52` `SaleEndDate > DateTime.UtcNow` — [Verified].
- `Areas/Admin/Views/Coupons/Edit.cshtml:37-38` `<input type="date" asp-for="ExpiryDate" ...>`; `CartController.cs:140`, `CheckoutController.cs:228`, `CartController.cs:266, 614` so `coupon.ExpiryDate > DateTime.UtcNow` — [Verified].
- `Areas/Admin/Views/Banners/Edit.cshtml:61, 65` `<input type="date">`; `HomeController.cs:51` `StartDate <= DateTime.UtcNow && EndDate > DateTime.UtcNow` — [Verified].
- `DateTimeExtensions.cs:9-21`: `AsUtc()` coi `Unspecified` là UTC; chỉ được dùng cho hiển thị (`ToLocalFromUtc`), không dùng khi bind/save input admin — [Verified].
- Live DB: `Products.SaleEndDate` = `2026-12-31 00:00:00` (không offset) cho Product 2 — [Verified].
- Trộn hiển thị: `Admin/OrdersController.cs:213` hiển thị `OrderDate.ToLocalFromUtc()` nhưng `:279` CSV dùng raw `o.OrderDate.ToString("yyyy-MM-dd HH:mm")` — [Verified].
- `Dockerfile:17-18` cấu hình `TZ=Asia/Ho_Chi_Minh` → local server = UTC+7 — [Verified].

## Expected vs Actual
- Expected: input ngày/giờ local được quy đổi UTC (`TimeZoneInfo`/`AsUtc` sau khi SpecifyKind Local hoặc lưu date-only với quy ước rõ ràng) trước khi lưu/so sánh; export dùng cùng local conversion với UI.
- Actual: lưu wall-clock local dưới dạng Unspecified; so sánh với UTC → sale/coupon/banner sống thêm ~7h; ngược lại nếu server TZ=UTC thì giá trị hiển thị lệch.

## Failure scenario & impact
Admin đặt sale kết thúc `2026-12-31 23:00` (giờ VN) cho sản phẩm; DB lưu `2026-12-31 23:00:00`; `IsOnSale` so với UTC now → sale vẫn active đến `2027-01-01 06:00` giờ VN (trễ 7 giờ), giá giảm áp dụng ngoài dự kiến. Coupon hết hạn ngày `2026-12-31` vẫn dùng được đến 07:00 ngày 31/12? Thực tế hết hạn lúc 07:00 ngày 31/12 giờ VN thay vì 00:00, tùy cách hiểu; chắc chắn lệch 7h. CSV đơn hàng xuất giờ UTC trong khi màn hình giờ VN → đối soát lệch.

## Drift dimension
Edge cases/data integrity (timezone) + Cross-layer contract (UI input vs BE/DB).

## Recommended fix
- Chuẩn hóa khi bind/save: date-only dùng `DateOnly`/UTC start-of-day theo `Asia/Ho_Chi_Minh`; datetime-local convert `TimeZoneInfo.ConvertTimeToUtc` (hoặc `DateTime.SpecifyKind(value, Local).ToUniversalTime()`) trước khi lưu.
- Hiển thị lại form bằng `ToLocalFromUtc()` tương ứng; `SaleEndDate` trong API trả UTC đúng.
- Sửa `ExportCsv`/các export dùng `ToLocalFromUtc()` thống nhất; thêm test timezone với TZ cố định.

## Verification steps
1. Tạo Product với SaleEndDate = giờ VN; kiểm tra DB lưu UTC tương ứng và `IsOnSale` hết đúng thời điểm.
2. Tạo Coupon ExpiryDate = hôm nay; kiểm tra `ResolveCouponAsync` hết hạn đúng đầu/ngày theo quy ước đã chọn.
3. Export CSV đơn và so giờ với UI `/Admin/Orders` → khớp.
4. Chạy test với TZ=UTC và TZ=Asia/Ho_Chi_Minh → cùng kết quả nghiệp vụ.

## Links
- Source rule: [[BR-DB-06_datetime-utc-contract]]
- Liên quan: —

## Fix Verification
- **Status:** fixed (batch wave 19) · **fix_commit:** `ca063d3` · **red_commit:** `a49b556` · **baseline:** `d9229ad` (branch `fix/db-datetime-tz`) · **integrator HEAD:** `5cedb7b`.
- **Root cause:** date-only inputs (coupon expiry, banner schedule, sale end) và hiển thị/CSV/API/SignalR/review/seeder trộn local-vs-UTC không nhất quán → coupon hết hạn sớm/muộn theo giờ server, date-only lưu UTC midnight thay vì hết ngày VN, CSV/API lệch múi giờ.
- **Fix tóm tắt:** `DateTimeExtensions` thêm `StoreDateInputToStartUtc`/`StoreDateInputToEndUtc` (date-only Unspecified → 00:00 / 23:59:59.9999999 VN UTC+7; explicit Utc/Local giữ nguyên); `Coupon` thêm `IsExpiredAt`/`IsValidAt`/`IsValid`/`IsUsableAt` expression; `CouponsController` normalize expiry (date-only → hết ngày VN inclusive), legacy past check, CSV VN date; Coupon Create/Edit/Index views store-date input/display; `BannersController` reuse helper; `Dashboard` ActiveCoupons predicate; Admin `OrdersController` CSV VN time/filename; `OrdersApiController` `orderDate/paidAtUtc` `AsUtc` (Z); `CartController`/`CheckoutController` coupon expiry predicates + SignalR times store-local; `DemoDataSeeder` banner/coupon VN day boundaries; `Details` review date store-local; giữ sale end sub-minute tick (CATALOG-014) + banner schedule (ADMIN-016).
- **Files changed (15):** `DateTimeExtensions.cs`, `Coupon.cs`, `CouponsController.cs` (Admin), `BannersController.cs`, `CartController.cs`, `CheckoutController.cs`, `OrdersController.cs` (Admin), `OrdersApiController.cs`, `DashboardController.cs`, `DemoDataSeeder.cs`, `ProductsController.cs`, views `Coupons/Create/Edit/Index`, `Products/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_DB-012_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `a49b556` (chỉ thêm test file) — red proof bởi code inspection: baseline expiry date-only/CSV lệch; HEAD → 12/12 pass.
  - Targeted `AuditFix_ISSUE_DB_012` (worktree) → Total 12, Passed 12, Failed 0, Skipped 0; related 259/259 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1132, Failed 0, Skipped 0, Total 1132; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 19 (seq 837, HEAD `5cedb7b`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1223, Failed: 0, Skipped: 0, Total: 1223` (+103 từ batch 18; không transient flake); 23 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 23/23 2 lần ổn định; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 801) · critic-8 PASS (seq 804) · integrator-4 batch wave 19 PASS (seq 837) · coordinator duyệt (seq 838).
- **Alias resolved:** [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]], [[ISSUE-PRICING-003_coupon-expiry-date-timezone]], [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]], [[ISSUE-ADMIN-016_banner-schedule-validation-tz]], [[ISSUE-STOCK-010_review-date-timezone-drift]] (cùng fix `ca063d3`; các alias ghi prior phase commits tương ứng).
- **Residual (non-blocking):** legacy coupon expiry lưu UTC midnight (từ trước migration) không tự convert; heuristic `IsExpiryInPast` phân biệt minute-aligned legacy; coupon `ExpiryDate` date-only inclusive end-day VN (khác hành vi cũ UTC midnight); `StoreDateInputToEndUtc` MaxValue guard; CSV date VN theo store TZ; SignalR times local VN; test real SQLite `MigrateAsync`; view test source/controller; `CouponsController` legacy bypass vẫn giữ cho coupon cũ chưa edit.
