---
id: BR-DB-03
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Entities/OrderItem.cs
  - TaiNgheVN.Core/Entities/PurchaseOrder.cs
tags:
  - audit/db
  - db/integrity
  - db/foreign-keys
  - db/cascade
---

# BR-DB-03 — Referential integrity và cascade phải khớp với nghiệp vụ xóa/sửa

## Rule statement
Mọi tham chiếu giữa entity (đặc biệt `OrderItem.VariantId`, `PurchaseOrderItem.VariantId`) phải được ràng buộc FK hoặc guard ở app; xóa entity cha (Product, Variant, User) phải xử lý đúng các bảng con theo nghiệp vụ, không để orphan hoặc 500 ngoài ý muốn.

## Source of truth
- `AppDbContext.cs:74-77` (Product→Category SetNull), `:97-100` (Order→User SetNull), `:104-116` (OrderItem chỉ có FK Order + Product Restrict), `:210-222` (Variant→Product Cascade), `:265-279` (PurchaseOrderItem→Product Restrict, không FK Variant), `:294-315` (UserAddress/ReturnRequest), `:330-433` seed.
- Snapshot: `AppDbContextModelSnapshot.cs:591-622` (OrderItems chỉ index OrderId/ProductId), `:1060-1092` (PurchaseOrderItems chỉ FK Product/PurchaseOrder).

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Admin Edit cho xóa variant khỏi form (`Products/Edit.cshtml:181+`) | — | `/api/products/{id}` trả variantId | `ProductsController.cs:403-407` `RemoveRange` variant không kiểm tra OrderItems | `OrderItems.VariantId`, `PurchaseOrderItems.VariantId` là INTEGER không FK/index; `PurchaseOrderItems.ProductId` FK Restrict |

Bằng chứng:
- `OrderItem.cs` có `VariantId` (int) + `VariantInfo` snapshot; `AppDbContext.cs:104-116` không cấu hình quan hệ nào tới `ProductVariant`.
- `ProductsController.cs:504-508` chỉ gọi `_repo.HasOrdersAsync(id)`; `ProductRepository.cs:20-21` chỉ kiểm tra `OrderItems`, bỏ qua `PurchaseOrderItems` (FK Restrict ở `AppDbContext.cs:277`).
- Cascade [Verified]: xóa User → `UserAddresses`, `UserCarts`, `WishlistItems`, `Reviews`, `ReturnRequests` Cascade; `Orders.UserId` SetNull (`AppDbContext.cs:97-100, 148-162, 165-180, 229-232, 294-315`). Hệ quả: xóa khách hàng xóa luôn lịch sử RMA (`ReturnRequests`).

## Consistency verdict
**Không nhất quán** — thiếu FK cho VariantId ([Verified]) và guard xóa Product thiếu PurchaseOrderItems ([Verified]).

## Gaps/edge cases
- Variant bị xóa khỏi Product Edit dù đã có OrderItems dùng nó → dữ liệu lịch sử chỉ còn `VariantInfo`, các luồng hoàn/hủy phải fallback cộng `Product.Stock` ([ISSUE-DB-007_variantid-no-fk-orphan-refs]).
- Xóa Product đang nằm trong PurchaseOrderItem → SQLite FK (Microsoft.Data.Sqlite bật FK mặc định) ném `DbUpdateException` không bắt → 500 ([ISSUE-DB-008_product-delete-po-guard-missing]).
- Xóa User xóa cascade ReturnRequests/Reviews: cần xác nhận chủ đích retention/audit; hiện không có soft-delete hay chuyển owner.

## Linked issues
- [[ISSUE-DB-007_variantid-no-fk-orphan-refs]]
- [[ISSUE-DB-008_product-delete-po-guard-missing]]

## Evidence
`AppDbContext.cs:104-116, 265-279, 294-315`, `AppDbContextModelSnapshot.cs:591-622, 1060-1092`, `ProductsController.cs:403-407, 504-508`, `ProductRepository.cs:20-21` — [Verified].
