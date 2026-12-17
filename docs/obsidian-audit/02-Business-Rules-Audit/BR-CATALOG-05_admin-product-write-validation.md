---
id: BR-CATALOG-05
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CategoriesController.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Core/Security/HtmlSanitizer.cs
  - TaiNgheVN.Web/Services/UploadValidator.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileStorageService.cs
  - TaiNgheVN.Web/Views/Products/Create.cshtml
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/catalog
  - admin/validation
---

# BR-CATALOG-05 — Ghi sản phẩm Admin: validation, upload, HTML/JSON, xóa

## Rule statement
- Chỉ `Admin`/`Manager` được Create/Edit/Delete sản phẩm; mọi POST có anti-forgery; Edit dùng optimistic concurrency (`ConcurrencyStamp`).
- Dữ liệu sản phẩm phải hợp lệ trước khi ghi: `Name` required ≤200, `Price > 0`, `Stock ≥ 0`, `CategoryId` tồn tại (nếu có), `SalePrice` null hoặc `0 < SalePrice < Price`, `SaleEndDate` hợp lệ; variant: Color/OptionName/SKU required + SKU unique toàn hệ thống, `PriceType ∈ {base, extra, fixed}`, `fixed → Price > 0`, `ExtraPrice ≥ 0`, `Stock ≥ 0`.
- Ảnh upload: chỉ jpg/jpeg/png/gif/webp ≤5MB, magic bytes khớp extension; lưu vào `wwwroot/user-uploads/products`.
- `Description` HTML được allowlist sanitize khi render; `TechSpecsJson` là JSON object string→string.
- Không cho xóa sản phẩm đã có đơn/nhập kho; xóa ảnh cũ/sửa ảnh không được làm hỏng DB khi SaveChanges fail.

## Source of truth
`ProductsController.cs` L202-254 (Create), L269-462 (Edit), L487-525 (Delete); `UploadValidator.cs` L12-83; `LocalFileStorageService.cs` L25-69; `HtmlSanitizer.cs` L42-219; `AppDbContext.cs` L56-78, L209-222, L264-279, L148-190.

## Cross-layer matrix [UI | FE | API | BE | DB]

| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Create.cshtml` L48 (Price), L94 (SalePrice step 1000, **không min**), L101 datetime-local; `Edit.cshtml` L107 `min="0"`, L114 `asp-format` | Chỉ client-side; Create thiếu min; timezone không chuyển đổi |
| FE | `_TechSpecsEditor.cshtml` L95-114 serialize JSON keys; `Edit.cshtml` L333-339 reindex `Variants[i].*`; L280-299 ẩn/hiện Price/ExtraPrice và reset về 0 | Hoạt ổn định; không chặn dữ liệu dị dạng khi POST trực tiếp |
| API | Không có API ghi sản phẩm (chỉ `/api/products` read-only) | N/A |
| BE | `ProductsController.Create/Edit` chỉ dựa `ModelState` DataAnnotations của entity; variant check tay L280-314; **không** check SalePrice/SaleEndDate/CategoryId; `RemoveVariantNavigationModelState` L469-477; upload `UploadValidator.ValidateMany` L213/L330 | Thiếu validation → [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]], [[ISSUE-CATALOG-015_product-invalid-categoryid-fk-500]], [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]] |
| DB | `AppDbContext.cs` L56-78 không CHECK SalePrice/Category; L216 SKU unique (binary/case-sensitive); L277 `PurchaseOrderItem.Product` `Restrict`; L188, L179, L161, L247 cascade/restrict liên quan xóa | SKU case-sensitive lệch app-level; xóa sản phẩm có PO → [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]]; side-effect file trước commit → [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]] |

## Consistency verdict
Luồng upload đạt yêu cầu bảo mật cơ bản: extension allowlist + magic bytes (`UploadValidator.cs` L34-68) + storage validate lần 2 (`LocalFileStorageService.cs` L27-35) + path traversal guard khi xóa (L58-63); có test (`SecurityAuditTests.cs` L130-147, `SwarmHardeningTests.cs` L199-250). **Không** có lỗi upload đã xác nhận.

Tuy nhiên lớp validation ghi sản phẩm **không đồng bộ** với DB/UI: thiếu range cho `SalePrice`, thiếu tồn tại `CategoryId`, thiếu kiểm tra tham chiếu PO khi xóa, và các thao tác file diễn ra trước khi DB commit. `HtmlSanitizer` chỉ được gọi lúc render `Details.cshtml` L12/365 (API `ProductsApiController.Details` L65 trả `Description` raw — consumer phải tự sanitize; Admin textarea Razor-encode an toàn).

## Gaps / edge cases
- `Product` binding cho phép overpost `Stock`, `ImageUrl`, `ConcurrencyStamp`, `CreatedDate`; Edit bỏ qua `ImageUrl` (chỉ thay khi có file) nhưng `Stock` bị ghi đè bởi tổng variant nếu `postedVariants.Count > 0` (L442-445); khi `postedVariants.Count == 0` giữ `product.Stock` bind (readonly field).
- Tổng stock variant (L444) tính trên `postedVariants` kể cả row có `Id` không thuộc sản phẩm (bị `continue` ở L415) → có thể thổi phồng `Product.Stock` [Verified code; cần role Admin/Manager để gửi].
- SKU: check trùng trong cùng product dùng `OrdinalIgnoreCase` (L281, L294) + DB unique binary; check chéo product dùng `skuList.Contains` (SQLite binary) → `ABC` vs `abc` khác product lọt [Verified code; SQLite collation mặc định BINARY].
- `TechSpecsJson` không validate schema/length phía server; các view tự `try/catch` khi deserialize (`_ProductCard.cshtml` L20-63, `Details.cshtml` L33-37, `Home/Index.cshtml` L13-69, `CompareController.cs` L48-59, `Compare/Index.cshtml` L260-269) → JSON hỏng chỉ âm thầm mất thông số.
- `Description` không giới hạn độ dài; `TechSpecsJson` TEXT không giới hạn.
- Tạo sản phẩm mới không có variant (form Create không render variant editor); muốn thêm variant phải tạo rồi Edit.
- Xóa sản phẩm cascade: `WishlistItem`, `Review`, `ProductImage`, `UserCartItem` bị xóa theo; Cart item của user khác bị Remove [Verified `AppDbContext.cs` L161, L179, L189, L247]; có thể là chủ đích nhưng không có log.
- `HasOrdersAsync` chỉ kiểm tra `OrderItems`; không kiểm tra `PurchaseOrderItems`/`ReturnRequests`.
- Edit bắt `DbUpdateConcurrencyException` (L457-461) nhưng không bắt `DbUpdateException` (SKU/FK).

## Linked issues
- [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]]
- [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]]
- [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]]
- [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]]
- [[ISSUE-CATALOG-015_product-invalid-categoryid-fk-500]]

## Evidence
- [[00-Audit-Dashboard]] · [[01-System-Design-Map]]
