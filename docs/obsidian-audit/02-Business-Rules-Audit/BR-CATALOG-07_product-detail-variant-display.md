---
id: BR-CATALOG-07
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Views/Products/_QuickView.cshtml
  - TaiNgheVN.Web/Views/Shared/_ProductCard.cshtml
  - TaiNgheVN.Web/Views/Compare/Index.cshtml
  - TaiNgheVN.Web/Models/ProductDetailViewModel.cs
  - TaiNgheVN.Web/Models/ProductListViewModel.cs
tags:
  - audit/catalog
  - ui/detail
---

# BR-CATALOG-07 — Trang chi tiết sản phẩm, chọn biến thể & hiển thị đánh giá

## Rule statement
- `GET /Products/Details/{id}` hiển thị: gallery (main + ProductImages), giá + sale badge variant-aware, tồn kho, chọn Color/Option qua `/Products/Variants/{id}`, nút Add/BuyNow chỉ bật khi variant chọn còn hàng, mô tả đã sanitize, thông số từ `TechSpecsJson`, đánh giá đã duyệt + badge "Đã mua".
- Khi đổi variant, giá, tồn kho, trạng thái nút, badge sale/giá gốc phải cập nhật đồng bộ với variant đang chọn.
- Review form chỉ hiện khi user đã mua (không Pending/Cancelled) và chưa review; review mới `IsApproved=false` chờ admin duyệt.

## Source of truth
`ProductsController.cs` `Details` L81-130, `Variants` L616-651, `QuickView` L567-582; `Details.cshtml` L6-91 (server compute), L201-355 (buy box), L580-715 (JS variant), L791-821 (rating); `_QuickView.cshtml`; `_ProductCard.cshtml`.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Details.cshtml` L201-215 badge/old price; L222-235 stock; L237-269 variant buttons; L272-318 add/buy forms; L363-365 `Html.Raw(safeDescription)`; L468-499 reviews | Sale badge product-level; variant rendering không có old price |
| FE | `Details.cshtml` L583-715: fetch `/Products/Variants/{id}`, chọn variant, `updateSelection` L652-714 chỉ cập nhật `priceEl`, stock, SKU, nút; **không** cập nhật badge `-x%`/giá gốc | **Drift** → [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]] |
| API | `ProductsController.Variants` L627-648 trả `price`, `priceType`, `stock`, `sku`, `priceFormatted` — **không** trả `originalPrice`/`isOnSale`/`discountPercentage` | FE không thể render badge đúng dù muốn |
| BE | `Details` L91-127; `hasPurchased`/`verifiedBuyerIds` chỉ tính khi `IsAuthenticated` (L98-110) | Guest không thấy badge "Đã mua" (Low, BR gaps) |
| DB | `AppDbContext.cs` L165-180 Review unique `(UserId, ProductId)`, cascade; `ProductImage` cascade | Khớp |

## Consistency verdict
- Server render trang Details variant-aware và sanitize mô tả đúng (`HtmlSanitizer` L12); QuickView/Compare/Card cùng công thức variant-aware.
- **Drift FE/BE** đã xác nhận khi chọn variant: giá cập nhật nhưng badge giảm giá/giá gốc giữ theo product-level, nên variant `fixed` (không sale) vẫn hiện badge "-x%" của product; variant `extra` hiển thị % sai. API `/Products/Variants/{id}` thiếu trường để FE tính đúng.
- Badge "Đã mua" phụ thuộc trạng thái đăng nhập của người xem (guest không thấy) — không sai dữ liệu, nhưng không nhất quán hiển thị.

## Gaps / edge cases
- `Details` L13-14 chọn default variant: ưu tiên variant còn hàng rẻ nhất, nếu hết hàng chọn variant đầu; `_ProductCard` L12 chọn variant còn hàng đầu tiên (khác thứ tự giá) — chấp nhận được (ý định khác nhau).
- JS đổi màu: option không khả dụng bị `disabled` nhưng `selectedOption` cũ không reset; nếu cặp color+option không tồn tại → nút bị disable với text "Không có sẵn" (L652-683) — chặn đúng, nhưng trạng thái active của option cũ vẫn hiển thị [UX Low].
- Variant color/option display dùng `Distinct().OrderBy` (L239-240) — không giữ thứ tự nhập của Admin.
- `Details` L118-127 `AverageRating`/`ReviewCount` tính từ approved; QuickView L577-580 tương tự; nhất quán.
- `Review` form UI `maxlength="1000"` (L452) khớp `AppDbContext.cs` L168 `HasMaxLength(1000)`; server validation review thuộc phạm vi area STOCK.
- Guest view `verifiedBuyerIds` không có (L470 dùng list rỗng) — note lại, không mở issue riêng.

## Linked issues
- [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]]
- [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]]
- [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]]

## Evidence
- [[00-Audit-Dashboard]] · [[01-System-Design-Map]]
