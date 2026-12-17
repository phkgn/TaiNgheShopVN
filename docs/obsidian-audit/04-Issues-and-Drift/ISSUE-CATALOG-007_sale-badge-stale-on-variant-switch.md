---
id: ISSUE-CATALOG-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 58065ba
source_files:
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Entities/Product.cs
tags:
  - audit/catalog
  - drift/ui-be
  - pricing
---

# ISSUE-CATALOG-007 — Đổi variant ở trang Details không cập nhật sale badge/giá gốc; badge ban đầu dùng % cấp product

## Summary
[Verified] Trang chi tiết render badge `-x%` và giá gốc theo `product.DisplayIsOnSale` / `product.DisplayDiscountPercentage` (cấp product, dựa `SalePrice`/`Price`). Khi chọn variant khác, JS `updateSelection` chỉ đổi text `#displayPrice` theo `match.price`, không cập nhật badge, không có giá gốc gạch ngang, và `GET /Products/Variants/{id}` không trả các trường cần để tính. Variant `fixed` không hưởng sale vẫn hiển thị badge giảm giá của product.

## Severity rationale
Medium: hiển thị giá khuyến mãi sai/gây hiểu lầm cho khách (giá hiển thị cập nhật đúng nhưng % giảm và giá gốc sai/thiếu); rủi ro khiếu nại quảng cáo sai giá; không gây lỗi giao dịch vì giá tính ở server đúng (`EffectivePrice`).

## Evidence
- [Verified] `TaiNgheVN.Web/Views/Products/Details.cshtml` L13-15: `defaultVariant` ưu tiên variant còn hàng rẻ nhất; `defaultPrice = defaultVariant.EffectivePrice`.
- [Verified] Cùng file L201-219: khối variant render `#displayPrice = defaultPrice`, và `@if (product.DisplayIsOnSale && product.DisplayDiscountPercentage > 0) { <span class="badge badge--danger">-@product.DisplayDiscountPercentage%</span> }` — badge cấp product, không theo variant đang chọn; không render giá gốc/old cho nhánh variant.
- [Verified] `TaiNgheVN.Core/Entities/Product.cs` L96-99: `DisplayIsOnSale` chỉ cần **có ít nhất một** variant `base`/`extra`; `DisplayDiscountPercentage` tính từ `SalePrice/Price` của product.
- [Verified] `Details.cshtml` L608-618 fetch `/Products/Variants/{id}`; L652-714 `updateSelection` chỉ `priceEl.textContent = Number(match.price)...` (L685), cập nhật stock/SKU/nút, **không** đổi badge/old price.
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L616-651 `Variants` trả `{ id, color, optionName, price, priceType, stock, sku, priceFormatted }` — không có `originalPrice`, `isOnSale`, `discountPercentage`.

## Expected vs Actual
- Expected: mỗi variant hiển thị đúng `displayPrice`, giá gốc tương ứng, % giảm (0 nếu variant `fixed`), và cập nhật khi đổi variant; hoặc không hiển thị badge/giá gốc cấp product khi đang ở chế độ variant.
- Actual: product có 1 variant `base` sale + 1 variant `fixed` không sale: user chọn `fixed` vẫn thấy badge `-x%` của product cạnh giá `fixed`; đổi giữa 2 variant `base`/`extra` chỉ đổi số tiền, badge % giữ nguyên % của `SalePrice` dù chênh lệch giá/giá gốc của variant `extra` khác.

## Failure scenario & impact
1. Admin tạo product `Price=1.000.000`, `SalePrice=900.000` (10%): variant A `base` (900.000₫), variant B `fixed` 1.200.000₫.
2. Trang Details mặc định có thể chọn A (rẻ nhất) → hiện `900.000₫` + `-10%` (đúng ngẫu nhiên).
3. User bấm B → giá hiện `1.200.000₫` nhưng badge vẫn `-10%` → quảng cáo sai giá giảm cho variant không sale; khách có thể phản ánh/đối chiếu với giá bán thực.
4. Variant `extra` +200.000₫ theo sale 900.000+200.000=1.100.000₫ so giá gốc 1.200.000₫ là ~8.3% nhưng badge hiển thị 10%.

## Drift dimension
FE/UI ↔ BE/API contract drift (variant price display state) + business-rule display consistency (DisplayIsOnSale cấp product vs variant).

## Recommended fix
- Mở rộng DTO `/Products/Variants/{id}` trả `originalPrice` (tính theo `PriceType`: base → `product.Price`, extra → `product.Price + ExtraPrice`, fixed → null), `isOnSale`/`discountPercentage` theo variant (chỉ >0 với base/extra khi product on sale).
- Trong `updateSelection`: cập nhật đồng thời `#displayPrice`, badge, giá gốc (hoặc ẩn khi không sale) — hoặc render badge/giá gốc động từ dữ liệu variant ngay từ Razor.
- Thêm test JS/E2E Playwright: chuyển variant giữa base/fixed/extra và assert text giá + badge/old.

## Verification steps
1. Tạo sản phẩm thử 2 variant (`base` sale, `fixed`), mở Details.
2. Chọn từng variant: giá, badge %, giá gốc phải khớp `EffectivePrice` và quy tắc `DisplayIsOnSale`.
3. Kiểm tra JSON `/Products/Variants/{id}` có đủ trường đã định nghĩa.

## Links
- Source rules: [[BR-CATALOG-01_display-price-sale]], [[BR-CATALOG-07_product-detail-variant-display]]
- Related: [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 8) · **fix_commit:** `58065ba` · **red_commit:** `f43c837` · **baseline:** `e6d3e97` (branch `fix/catalog-badge`, worktree `fix-catalog-badge`; worktree parent docs commit `fbb218d`) · **merge HEAD:** `1964904`.
- **Root cause:** product detail ban đầu render giá/giảm giá theo variant mặc định nhưng khi user đổi variant, JS `updateSelection` chỉ đổi `#displayPrice` mà không cập nhật original price/badge; API `GET /Products/Variants/{id}` không trả `originalPrice`/`isOnSale`/`discountPercentage` theo variant → badge sale/original price stale (vd variant fixed không sale vẫn hiện badge/giá gốc của variant base/extra).
- **Fix tóm tắt:** thêm helper SSOT trên `Product`: `GetVariantEffectivePrice` (base=`CurrentPrice`, extra=`CurrentPrice+ExtraPrice`, fixed=`Price`), `IsVariantOnSale` (`IsSaleApplicable && base/extra`; fixed luôn false), `GetVariantOriginalPrice` (base=`Price`, extra=`Price+ExtraPrice`, null nếu không sale/hết hạn), `GetVariantDiscountPercentage`; refactor `Min/MaxVariantPrice` + `DisplayOriginalPrice` dùng helper; API `/Products/Variants/{id}` thêm `originalPrice`/`isOnSale`/`discountPercentage`; `Details.cshtml` render block giá gốc/badge từ `defaultVariant` helpers, JS `updateSelection` cập nhật `#displayOriginalPrice`/`#displayDiscountBadge` text + `d-none` bằng `textContent`/`classList` (không `innerHTML`), nhánh non-variant dùng `DisplayIsOnSale/DisplayPrice/DisplayOriginalPrice/DisplayDiscountPercentage` tương đương; giữ auth/DB schema/`EffectiveStock`.
- **Files changed (4):** `TaiNgheVN.Core/Entities/Product.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Web/Views/Products/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-007_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `f43c837` (chỉ thêm test file) — red proof bởi code inspection: baseline API thiếu 3 property (property assertions fail), view thiếu IDs/helper calls (view/script tests fail) → 4 test fail plausibly.
  - Targeted `AuditFix_ISSUE_CATALOG_007` (worktree, real `MigrateAsync` SQLite + real controller/repo) → Total 4, Passed 4, Failed 0, Skipped 0; regression (`CATALOG-007 + CATALOG-001 + CATALOG-002 + DB-011 + Sale/Variant/ProductPrice`) → 54/54 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 570, Failed 0, Skipped 0, Total 570; `has-pending-model-changes` EXIT 0; không schema/migration change.
  - Integrator wave 8 (seq 443, HEAD `1964904`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 620, Failed: 0, Skipped: 0, Total: 620` (+54 từ wave 7D); 17 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 422) · critic-7 PASS (seq 429) · integrator-4 wave 8 PASS (seq 443) · coordinator duyệt (seq 444).
- **Residual (non-blocking):** view/JS test là static string-presence + API/server math integration, không chạy browser/Playwright; `updateSelection` early-return khi variant combo không match vẫn giữ giá/badge trước (stale-price pre-existing, ngoài scope); discount nhỏ round 0% hiện giá gốc gạch nhưng không badge (consistent product-level `DisplayDiscountPercentage`); `Math.Round` banker's rounding có thể round .5 xuống (consistent formula cũ); `defaultPrice` view dùng `ProductVariant.EffectivePrice` (phụ thuộc Product nav fixup) còn JS/API dùng `Product.GetVariantEffectivePrice` (bình thường giống nhau, lệch lý thuyết nếu variants detached không có Product); các surface khác (product-card/QuickView/Compare) vẫn dùng product-level `DisplayDiscountPercentage` (ngoài scope Details); parent của fix commit gồm docs commit `fbb218d` (không phải worker).
