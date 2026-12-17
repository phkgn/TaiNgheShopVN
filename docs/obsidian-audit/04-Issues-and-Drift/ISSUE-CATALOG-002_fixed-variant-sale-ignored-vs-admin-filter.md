---
id: ISSUE-CATALOG-002
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 77babc8
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Infrastructure/Data/ExtendedCatalogSeed.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Tests/Phase2FixTests.cs
tags:
  - audit/catalog
  - drift/pricing
  - state-sync
---

# ISSUE-CATALOG-002 — Sale sản phẩm bị bỏ qua với variant `fixed`, nhưng Admin "Đang giảm giá" và seed vẫn coi là đang sale

## Summary
[Verified] Quy tắc hiện tại: variant `fixed` không hưởng `Product.SalePrice`; `DisplayIsOnSale` yêu cầu có ít nhất variant `base`/`extra` hoặc không có variant. Tuy nhiên (a) seed mở rộng tạo variant `PriceType="fixed"` cho các sản phẩm có `SalePrice`, nên storefront/cart bán đúng giá gốc chứ không giảm; (b) Admin filter `sale` chỉ kiểm tra `SalePrice < Price` + hạn, không kiểm tra variant → liệt kê các sản phẩm này là "Đang giảm giá"; (c) storefront `WhereSaleApplicable` loại chúng khỏi tab sale.

## Severity rationale
High: sai giá bán thực tế của hàng loạt sản phẩm seed (mất doanh thu dự kiến) và Admin nhìn thấy danh sách giảm giá không khớp storefront → quyết định merchandising sai; đây là mâu thuẫn SSOT nghiệp vụ giữa 3 lớp.

## Evidence
- [Verified] `TaiNgheVN.Core/Entities/Product.cs` L63-68 `EffectiveVariantPrice` (`fixed` → `v.Price`), L96 `DisplayIsOnSale => IsOnSale && (!HasVariants || Variants.Any(v => PriceType == "base" || PriceType == "extra"))`.
- [Verified] `TaiNgheVN.Tests/Phase2FixTests.cs` L115-126 khóa rule: fixed-only variants → `DisplayIsOnSale == false`, `DisplayPrice == fixed Price` (dù `IsOnSale == true`).
- [Verified] `TaiNgheVN.Web/Program.cs` L1018-1022: seed tạo variant `PriceType = "fixed"`, `Price = price ?? entity.Price`; L1006 gán `SalePrice = p.SalePrice` từ `ExtendedCatalogSeed`.
- [Verified] `TaiNgheVN.Infrastructure/Data/ExtendedCatalogSeed.cs` có sale + variant: L46-47 (Sony WH-1000XM6, Price 10.390.000, SalePrice 9.990.000), L54-55, L76-77, L91-92, L108-109 (các `SeedVariant(..., price: null, ...)` → Price = entity.Price).
- [Verified] Storefront sale filter: `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` L69-72 `WhereSaleApplicable` yêu cầu `!p.Variants.Any() || p.Variants.Any(v => PriceType == "base" || PriceType == "extra")`.
- [Verified] Admin sale filter: `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs` L42 `"sale" => query.Where(p => p.SalePrice.HasValue && p.SalePrice < p.Price && (!p.SaleEndDate.HasValue || p.SaleEndDate > now))` — không có điều kiện variant.
- [Verified] Hiển thị card: `TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml` L144-169 dùng `MinVariantPrice`/`DisplayIsOnSale` → sản phẩm fixed-only hiện giá gốc, không badge sale.

## Expected vs Actual
- Expected: một định nghĩa duy nhất "đang giảm giá" dùng chung cho storefront tab, card badge, Admin filter, seed; nếu muốn sản phẩm seed có sale thì variant phải `base`/`extra` (hoặc dùng giá sale cho `fixed`), nếu không thì Admin filter/storefront phải nhất quán loại trừ.
- Actual: cùng 1 product: `Product.IsOnSale == true`, `DisplayIsOnSale == false`; Admin filter coi là sale, Storefront tab/sale sort không coi là sale; seed vừa set SalePrice vừa tạo fixed variant.

## Failure scenario & impact
1. Admin mở `/Admin/Products?filter=sale` thấy Sony WH-1000XM6 "Đang giảm giá", nhưng `/Products?sort=sale` không có nó và card báo giá 10.390.000₫ (không phải 9.990.000₫).
2. Khách mua variant → `ResolvePriceAsync` (`CartController.cs` L166-172) dùng `variant.Price` = 10.390.000₫ → sale 400.000₫ không bao giờ được áp dụng.
3. Sau khi Admin đổi variant sang `base`, sale đột ngột có hiệu lực → giá thay đổi ngoài ý muốn.

## Drift dimension
Business logic consistency + cross-layer drift (Admin filter vs Storefront repository filter vs entity display) + seed/data integrity.

## Recommended fix
- Chốt 1 SSOT predicate, ví dụ thêm `Product.IsSaleApplicable` / dùng `DisplayIsOnSale` ở mọi nơi; sửa Admin filter dùng cùng điều kiện variant (hoặc EF-translatable tương đương `WhereSaleApplicable`).
- Sửa `ExtendedCatalogSeed`/`Program.cs` seed variant `PriceType = "base"` cho sản phẩm có SalePrice (hoặc bỏ SalePrice nếu muốn fixed).
- Thêm test: với sản phẩm seed có SalePrice, kiểm tra `DisplayPrice`/`DisplayIsOnSale`, `WhereSaleApplicable`, Admin filter cho cùng kết quả.

## Verification steps
1. Chạy seed dev, kiểm tra DB: các product có `SalePrice` và variants đều có `PriceType` ∈ {base, extra} (hoặc không có SalePrice).
2. So sánh `GET /Admin/Products?filter=sale` với `GET /Products?sort=sale`: cùng tập ID.
3. Test `ProductRepository.SearchAsync(sort:"sale")` và `CountAsync(sort:"sale")` khớp nhau và khớp `DisplayIsOnSale`.

## Links
- Source rules: [[BR-CATALOG-01_display-price-sale]], [[BR-CATALOG-03_catalog-search-filter-pagination]], [[BR-CATALOG-07_product-detail-variant-display]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 1) · **fix commit:** `77babc8` · **red commit:** `e80740a` · **branch:** `fix/catalog-fixed-sale`
- **Files changed (summary):** `TaiNgheVN.Core/Entities/Product.cs` (`IsSaleApplicable` + `IsSaleApplicableAt`), `TaiNgheVN.Infrastructure/Data/ExtendedCatalogSeed.cs` (variant không giá → `base`, có giá → `fixed`, heal seed legacy), `TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs` (dùng chung predicate sale), `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs` (filter sale dùng cùng predicate), `TaiNgheVN.Web/Program.cs` (seed variant theo SSOT), `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-002_Tests.cs` (mới).
- **Commands + raw result:**
  - `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter "FullyQualifiedName~AuditFix_ISSUE_CATALOG_002_Tests"` → Total 6, Passed 6, Failed 0, Skipped 0.
  - `dotnet test TaiNgheVN.sln` (pre-integration) → Failed 0, Passed 233, Skipped 0, Total 233.
  - Integrator wave 1 (seq 117, HEAD `6254b84`): build 0 warn / 0 err, `Failed: 0, Passed: 263, Skipped: 0, Total: 263`.
- **Gate confirmations:** prover-catalog PASS (seq 97) · critic-2 PASS (seq 104) · integrator-test wave 1 PASS (seq 117).
- **Aliases resolved:** none.
