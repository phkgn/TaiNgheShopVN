---
id: ISSUE-CATALOG-007
type: issue
severity: Medium
status: open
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
