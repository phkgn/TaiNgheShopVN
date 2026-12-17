---
id: ISSUE-ADMIN-010
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 2fa8567
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/admin
  - audit/issue
  - drift/cross-layer-contract
  - dimension/business-logic
---

# ISSUE-ADMIN-010 — `CouponsController.Create` thiếu validate `MinOrderAmount`/`MaxUsage` (và hạn dùng quá khứ) so với Edit/UI

## Summary
`CouponsController.Edit` kiểm tra `MinOrderAmount >= 0`, `MaxUsage >= 0` bằng `ModelState.AddModelError`, nhưng `CouponsController.Create` **không** kiểm tra hai trường này; entity `Coupon` cũng không có `[Range]` cho chúng. Form HTML có `min="0"` (client-only). POST tay (hoặc request sửa) có thể tạo coupon `MinOrderAmount`/`MaxUsage` âm; cả Create/Edit cho phép `ExpiryDate` quá khứ với `IsActive=true`.

## Severity rationale
**Medium** — phá vỡ quy tắc nghiệp vụ coupon: giá trị âm bị lưu vào DB, gây hành vi checkout kỳ dị (coupon áp cho mọi đơn hoặc áp ở giỏ rồi fail ở bước tạo đơn); không phải lỗi bảo mật leo quyền.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs:30-42` (`Create`): chỉ check Code rỗng/trùng, `DiscountPercent` 1–100, `MaxDiscountAmount >= 0` (L33–36); không check `MinOrderAmount`, `MaxUsage`, `ExpiryDate` [Verified].
- `:71-77` (`Edit`): có check `MinOrderAmount < 0`, `MaxUsage < 0` → chứng tỏ quy tắc tồn tại nhưng thiếu đồng bộ [Verified].
- `TaiNgheVN.Core/Entities/Coupon.cs:22,25` — `MinOrderAmount`, `MaxUsage` không có `[Range]`; `:11-16` DiscountPercent/MaxDiscountAmount có annotation [Verified].
- `Views/Coupons/Create.cshtml:55,62` — input `MinOrderAmount`/`MaxUsage` có `min="0"` (HTML5, bypass được) [Verified].
- `TaiNgheVN.Web/Controllers/CartController.cs:268-272` — `if (coupon.MaxUsage > 0 && coupon.TimesUsed >= coupon.MaxUsage)` (MaxUsage âm bỏ qua check); `if (total < coupon.MinOrderAmount)` (MinOrderAmount âm luôn pass) [Verified].
- `CheckoutController.cs:229-230` — cùng guard `MaxUsage > 0`; `:296-301` atomic update điều kiện `(c.MaxUsage == 0 || c.TimesUsed < c.MaxUsage)` → với MaxUsage=-1 điều kiện false → `couponUpdated == 0` → trả "Mã giảm giá không còn hiệu lực." [Verified].
- `Coupon.IsValid` (`Coupon.cs:35-38`) — `(MaxUsage == 0 || TimesUsed < MaxUsage)` → âm → false → admin list hiển thị "Hết hạn" [Verified].

## Expected vs Actual
- **Expected:** mọi write path (Create/Edit) chặn `MinOrderAmount < 0`, `MaxUsage < 0`, `ExpiryDate` quá khứ khi `IsActive=true`; thông báo lỗi rõ; DB không nhận giá trị vô lệ.
- **Actual:** POST Create với `MinOrderAmount=-1000000&MaxUsage=-1` (và `DiscountPercent=50`) qua `ModelState.IsValid` → lưu DB.
  - `MinOrderAmount` âm: coupon áp dụng cho đơn 0đ, bỏ qua điều kiện đơn tối thiểu.
  - `MaxUsage` âm: `ApplyCouponJson`/`ResolveCouponAsync` chấp nhận (check `>0` bỏ qua), nhưng atomic `ExecuteUpdate` ở checkout fail → khách áp mã trong giỏ thành công rồi bị chặn khi đặt hàng.
  - `ExpiryDate` quá khứ + `IsActive=true`: tạo xong ở trạng thái không dùng được nhưng hiển thị active/toggle.
- **Edit** chặn được `MinOrderAmount`/`MaxUsage` âm nhưng vẫn cho `ExpiryDate` quá khứ.

## Failure scenario & impact
1. Admin (hoặc request bị sửa) tạo coupon `SALE50`, `DiscountPercent=50`, `MinOrderAmount=-1`, `MaxUsage=-1`.
2. Khách thêm 1 sản phẩm bất kỳ, nhập SALE50 → giỏ báo "áp dụng thành công"; bấm đặt hàng → lỗi "Mã giảm giá không còn hiệu lực."; khách không hiểu, bỏ đơn.
3. Coupon âm xuất hiện trong `ExportCsv` và Dashboard `ActiveCoupons` (vì điều kiện `MaxUsage == 0 || TimesUsed < MaxUsage` → âm false, không tính active), UI "Hết hạn" gây khó xử lý; dữ liệu bẩn phải sửa tay.

## Drift dimension
Cross-layer contract/validation drift (FE `min=0` | BE Create thiếu | BE Edit có | Domain entity thiếu annotation) + business logic.

## Recommended fix
- Thêm `[Range(0, long.MaxValue)]` cho `MinOrderAmount`, `[Range(0, int.MaxValue)]` cho `MaxUsage` (và `TimesUsed >= 0`) trên `Coupon` để tự validate cả Create/Edit/FE.
- Bổ sung check tương tự Edit trong `Create` (nhất quán thông báo) hoặc tách helper `ValidateCoupon`.
- Validate `ExpiryDate`: nếu `IsActive` và `ExpiryDate < localToday` → thêm lỗi (hoặc tự set `IsActive=false` kèm cảnh báo).
- Thêm test POST Create/Edit với giá trị âm, expiry quá khứ.

## Verification steps
1. POST `/Admin/Coupons/Create` (antiforgery token hợp lệ) với `MinOrderAmount=-1`, `MaxUsage=-1`: trả về view kèm lỗi validation; DB không có row mới.
2. POST hợp lệ `MinOrderAmount=0`, `MaxUsage=0`: tạo thành công; `ExportCsv` thấy giá trị đúng.
3. Tạo coupon `ExpiryDate` = hôm qua, `IsActive=true`: bị từ chối hoặc bị tắt kèm cảnh báo rõ.

## Links
- Source rule: [[BR-ADMIN-04_coupon-admin-validation]]
- Related: [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 8) · **fix_commit:** `2fa8567` · **red_commit:** `1a8d92f` · **baseline:** `e6d3e97` (branch `fix/admin-coupon`, worktree `fix-admin-coupon`) · **merge HEAD:** `1964904`.
- **Root cause:** Admin `CouponsController.Create/Edit` không validate `MinOrderAmount`/`MaxUsage` ≥ 0, không chặn active + `ExpiryDate` quá khứ, Edit không chặn `MaxUsage < TimesUsed`, Create nhận `TimesUsed`/`Id` từ form (overposting), Toggle cho bật coupon quá hạn; entity `Coupon` thiếu Range annotation → nhập số âm/ngày quá khứ lọt vào DB và luật coupon lệch với pricing/checkout.
- **Fix tóm tắt:** thêm `[Range(0,long.MaxValue)] MinOrderAmount`, `[Range(0,int.MaxValue)] MaxUsage`, `[Range(0,int.MaxValue)] TimesUsed` trên `Coupon`; `ValidateCoupon` dùng chung Create/Edit kiểm tra `DiscountPercent 1..100`, `MaxDiscountAmount ≥ 0`, `MinOrderAmount ≥ 0`, `MaxUsage ≥ 0` (0 = unlimited), Edit reject `MaxUsage > 0 && MaxUsage < TimesUsed`, Create/Edit reject `IsActive=true` với `ExpiryDate` quá khứ (so ngày store-local `UtcToStoreLocal().Date`) nhưng cho phép draft inactive quá hạn; Create force `Id=0`, `TimesUsed=0` server-side; Edit override `Code/TimesUsed` từ DB, bỏ `ModelState` `Code`; `Toggle` reject bật coupon inactive đã quá hạn (giữ inactive), vẫn cho tắt coupon active quá hạn; view Create/Edit thêm `asp-validation-for` cho `ExpiryDate/MinOrderAmount/MaxUsage` + hint; giữ auth `[Authorize(Roles="Admin,Manager")]` + antiforgery, không đổi pricing/cart/checkout.
- **Files changed (5):** `TaiNgheVN.Core/Entities/Coupon.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Coupons/Create.cshtml`, `TaiNgheVN.Web/Areas/Admin/Views/Coupons/Edit.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-010_Tests.cs` (mới). Không đổi AppDbContext/migration/schema (chỉ DataAnnotations).
- **Commands + raw result:**
  - Red `1a8d92f` (chỉ thêm test file) — red rerun độc lập seq 433 (export `1a8d92f`) → **10 failed / 8 passed** (entity annotations âm, Create negative MinOrder/MaxUsage + past-active + smuggled TimesUsed, Edit negative/past/MaxUsage<TimesUsed, Toggle enable expired); HEAD → 18/18 pass.
  - Targeted `AuditFix_ISSUE_ADMIN_010` (worktree) → Total 18, Passed 18, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 584, Failed 0, Skipped 0, Total 584; không migration/model change.
  - Integrator wave 8 (seq 443, HEAD `1964904`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 620, Failed: 0, Skipped: 0, Total: 620` (+54 từ wave 7D); 17 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 418) · critic-8 PASS (seq 433) · integrator-4 wave 8 PASS (seq 443) · coordinator duyệt (seq 444).
- **Alias resolved:** [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]] (cùng fix `2fa8567`).
- **Residual (non-blocking):** không có DB CHECK constraint/migration (chỉ MVC/entity validation — raw SQL/non-MVC vẫn insert số âm được); expiry timezone boundary vẫn tách: validation so store-local date (UTC+7) còn `Coupon.IsValid`/Cart/Checkout so `ExpiryDate` (UTC midnight) với `DateTime.UtcNow` → coupon `ExpiryDate=today` (VN) hợp lệ lúc validate nhưng có thể invalid sau 00:00 UTC (07:00 VN) cùng ngày ([[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]] vẫn open); Edit giờ reject legacy active coupon quá hạn tới khi admin sửa ngày/deactivate (fail-closed, stricter); crafted POST `TimesUsed` âm bị `[Range]` chặn fail-closed (không reset im lặng); test controller trực tiếp không qua MVC model validation filter (annotation cover qua `Validator.TryValidateObject` + `ValidateCoupon`); Toggle vẫn cho bật coupon `IsActive=true` đã hết `MaxUsage` (IsValid vẫn false; ngoài scope expiry).
