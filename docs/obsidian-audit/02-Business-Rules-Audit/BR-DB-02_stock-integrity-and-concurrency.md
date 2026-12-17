---
id: BR-DB-02
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Core/Entities/ProductVariant.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/db
  - db/integrity
  - db/stock
  - db/concurrency
---

# BR-DB-02 — Tồn kho một nguồn sự thật, không âm, và optimistic concurrency phải phủ mọi write path

## Rule statement
Với sản phẩm có biến thể, nguồn chuẩn tồn kho là `ProductVariant.Stock`; `Product.Stock` chỉ là aggregate đồng bộ (`sum(variants)`). Mọi ghi giảm/hoàn/nhập phải atomic, không tạo tồn âm, và mọi cập nhật `Product` phải tôn trọng concurrency token `ConcurrencyStamp`.

## Source of truth
- Cấu hình: `AppDbContext.cs:63-65` (`ConcurrencyStamp` `IsConcurrencyToken`, max 36); `AppDbContext.cs:210-222` (ProductVariant).
- Ghi kho: `TaiNgheVN.Web/Services/StockService.cs:56-130` (Deduct), `:132-165` (ReturnOnCancel), `:167-190` (ImportFromPO), `:193-220` (ReturnItems), `:223-251` (Adjust).
- Ghi Product admin: `TaiNgheVN.Web/Controllers/ProductsController.cs:338-461`.

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Admin Edit hiển thị Stock readonly = tổng variant khi có variant (`Views/Products/Edit.cshtml:58-62`) | — | `/api/products` trả cả `p.Stock` và `variant.Stock` | Checkout variant dùng `ExecuteUpdate` có guard `Stock >= qty` (`StockService.cs:65-70`); non-variant dùng `Products.Stock` (`:88-92`) | Không có CHECK `Stock >= 0`, không trigger đồng bộ; live DB lệch `Product.Stock` vs `sum(variants)` |

Bằng chứng:
- Atomic decrement: `StockService.cs:65-70`, `:88-92` (`Where(x => x.Stock >= qty)` + `ExecuteUpdateAsync`) — [Verified] tốt.
- Seed tự lệch: `AppDbContext.cs:345` Product 1 `Stock = 25` nhưng variant 1 + 2 = 25 + 10 = 35 (`:407-408`).
- Live `TaiNgheVN.Web/TaiNgheVN.db`: Products 4, 5, 8, 10 có `Product.Stock != sum(variants)`: diff lần lượt −1, −1, +21, +10.
- `ProductsController.cs:442-445` đồng bộ `existing.Stock = postedVariants.Sum(...)`, nhưng `StockService` các nhánh khác (`:84, :118, :147, :181, :205, :239`) sửa tracked entity không bump `ConcurrencyStamp`.

## Consistency verdict
**Không nhất quán một phần** — decrement có guard atomic ([Verified]), nhưng dual SSOT đã drift thực tế ([Verified]) và concurrency token bị bypass bởi write kho ([Verified]).

## Gaps/edge cases
- Không có CHECK constraint / trigger; mọi bảo vệ nằm ở app layer, SQLite không cưỡng chế.
- Concurrent admin Edit (dùng hidden `ConcurrencyStamp`) vs bán hàng/hoàn kho (không đổi stamp) → `Edit` ghi đè `Stock` cũ, hồi sinh hàng đã bán (xem [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]]).
- Biến thể bị xóa: nhánh fallback cộng vào `Product.Stock` (`StockService.cs:149-155`), sau đó admin Edit/Adjust variant sẽ tính lại `sum(variants)` và nuốt số lượng đã hoàn.

## Linked issues
- [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]
- [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]]

## Evidence
`AppDbContext.cs:63-65, 345, 407-408`, `StockService.cs:65-70, 84, 88-92, 118, 147, 181, 205, 239`, `ProductsController.cs:341, 353, 442-450` — [Verified].
