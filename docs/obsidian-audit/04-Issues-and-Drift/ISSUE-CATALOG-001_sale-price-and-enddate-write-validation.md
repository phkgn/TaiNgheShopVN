---
id: ISSUE-CATALOG-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 2536909
source_files:
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Views/Products/Create.cshtml
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/catalog
  - drift/validation
  - data-integrity
---

# ISSUE-CATALOG-001 — Thiếu validation server cho `SalePrice`/`SaleEndDate` khi Admin ghi sản phẩm

## Summary
[Verified] `Product.SalePrice` không có DataAnnotation `Range`, và `ProductsController.Create/Edit` không kiểm tra `0 < SalePrice < Price`. POST trực tiếp (hoặc lỗi nhập liệu từ form Create không có `min`) có thể lưu `SalePrice` âm hoặc bằng 0 → `CurrentPrice` âm/0 chảy vào hiển thị và giỏ hàng.

## Severity rationale
High: ảnh hưởng trực tiếp giá bán/doanh thu (giá âm hoặc sản phẩm miễn phí) và ghi dữ liệu tài chính sai; chỉ cần role `Admin/Manager` hoặc sửa POST, không cần exploit phức tạp. DB không có CHECK constraint bảo vệ.

## Evidence
- [Verified] `TaiNgheVN.Core/Entities/Product.cs` L13-21: `Price` có `[Range(1, long.MaxValue)]`; `SalePrice`/`SaleEndDate` không có annotation/validation nào.
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` `Create` L205-233 và `Edit` L344-353 gán trực tiếp `product.SalePrice`/`SaleEndDate`, chỉ dựa `ModelState.IsValid`.
- [Verified] `Product.cs` L48-52: `IsOnSale = SalePrice.HasValue && SalePrice < Price && (...)`; `CurrentPrice = IsOnSale ? SalePrice.Value : Price` → `SalePrice=-100000` hoặc `0` đều thỏa và trả về giá âm/0.
- [Verified] Consumer: `TaiNgheVN.Web/Controllers/CartController.cs` `ResolvePriceAsync` L158-179 dùng `product.CurrentPrice` (non-variant) / `variant.Price`/`CurrentPrice + ExtraPrice` → giá âm/0 vào `CartItem.UnitPrice`.
- [Verified] `TaiNgheVN.Web/Views/Products/Create.cshtml` L94 `SalePrice` chỉ `step="1000"` không có `min`; `Edit.cshtml` L107 chỉ `min="0"` phía client và cho phép 0.
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L56-78 không có CHECK/validation cho `SalePrice`, `SaleEndDate`.

## Expected vs Actual
- Expected: server từ chối `SalePrice` nếu `SalePrice <= 0` hoặc `SalePrice >= Price`; `SaleEndDate` (nếu có) phải hợp lệ và theo UTC.
- Actual: mọi giá trị `long` đều được lưu; UI Edit cho phép 0; UI Create không giới hạn dưới. `SalePrice > Price` bị bỏ qua im lặng (không sale) thay vì báo lỗi.

## Failure scenario & impact
1. Manager nhập `SalePrice = -500000` (hoặc client bị lỗi/HTTP tamper) → `Product.IsOnSale = true`, `CurrentPrice = -500000`.
2. Storefront hiển thị giá âm; `Cart/Add` nhận `unitPrice = -500000`; dòng giỏ/đơn bị âm, tổng đơn sai hoặc bị clamp về 0 tùy `OrderMath.GrandTotal` → mất tiền hàng.
3. `SalePrice = 0` tương tự → sản phẩm miễn phí hợp lệ trên UI.

## Drift dimension
Cross-layer contract/validation drift (UI client-only constraint vs BE không validate vs DB không constraint) + data integrity (giá trị tài chính).

## Recommended fix
- Thêm validation vào `Product` (`[Range(1, long.MaxValue)]` cho `SalePrice` khi có giá trị + custom `IValidatableObject` hoặc validate trong controller: `SalePrice == null || (SalePrice > 0 && SalePrice < Price)`; `SalePrice` chỉ hợp lệ khi `SaleEndDate == null || SaleEndDate > DateTime.UtcNow`).
- Thêm `min="1"`/`max` client (Create + Edit) và thông báo lỗi rõ khi `SalePrice >= Price`.
- Cân nhắc DB CHECK constraint/trigger hoặc chặn ở service ghi duy nhất (SSOT) để mọi đường ghi (kể cả seed/import) tuân thủ.

## Verification steps
1. POST `/Products/Create` với `Price=1000000`, `SalePrice=-1` (và `0`, `1000000`, `2000000`) bằng role Admin → phải trả 200 kèm ModelState error, DB không đổi.
2. POST `/Products/Edit/{id}` tương tự; xác nhận `Product.SalePrice` không thay đổi.
3. Thêm unit/integration test cho `Product` validation và `CartController.ResolvePriceAsync` không bao giờ trả `unitPrice <= 0`.

## Links
- Source rules: [[BR-CATALOG-01_display-price-sale]], [[BR-CATALOG-05_admin-product-write-validation]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 2) · **fix commit:** `2536909` (rework, nối tiếp `a3b90b3`) · **red commit:** `a02d456` · **branch:** `fix/catalog-sale`
- **Reject → rework:** critic-2 reject lần đầu (seq 138) → worker rework commit `2536909` → prover-catalog recheck PASS (seq 144) → critic-2 recheck PASS (seq 143).
- **Files changed (summary):** `TaiNgheVN.Core/Entities/Product.cs` (validation `SalePrice`/`SaleEndDate`), `TaiNgheVN.Core/DateTimeExtensions.cs`, `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs` (server-side validation Create/Edit), `TaiNgheVN.Web/Views/Products/Create.cshtml`, `Edit.cshtml` (constraint client khớp BE), `TaiNgheVN.Tests/AuditFix_ISSUE_CATALOG-001_Tests.cs` (mới).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_CATALOG_001_Tests` → Total 32, Passed 32, Failed 0, Skipped 0.
  - Integrator wave 2 (seq 153, HEAD `277355a`): build succeeded 0 errors (1 warning CS8602 có sẵn), `Passed: 326, Failed: 0, Skipped: 0, Total: 326`; 12 migrations coherent.
- **Gate confirmations:** prover-catalog PASS (seq 144) · critic-2 PASS (seq 143, sau reject seq 138) · integrator-test wave 2 PASS (seq 153).
- **Aliases resolved:** none.
