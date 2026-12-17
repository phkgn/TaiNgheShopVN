---
id: BR-DB-05
type: business-rule
severity: Info
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Core/Entities/StockLog.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Entities/PurchaseOrder.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
tags:
  - audit/db
  - db/schema
  - db/enum
  - db/money
---

# BR-DB-05 — Tiền là `long` VND, enum lưu string, JSON lưu TEXT

## Rule statement
Tiền/điểm VND lưu `long`/`int` nguyên (không decimal column), phép chia dùng `decimal` ở `OrderMath`; mọi enum nghiệp vụ persistence qua `.HasConversion<string>()`; các trường JSON (`TechSpecsJson`, `ItemsJson`, `OldValuesJson/NewValuesJson`) lưu TEXT và consumer phải chịu được JSON lỗi.

## Source of truth
- `AppDbContext.cs`: `Order.Status`/`PaymentMethod` string (`:84-89`), `OrderLog.OldStatus/NewStatus` (`:130-135`), `StockLog.Type` (`:259`), `PurchaseOrder.Status` (`:271`), `ReturnRequest.Status` (`:312`), `Product.TechSpecsJson` TEXT (`:61`).
- `OrderMath.cs` dùng `(decimal)` cho discount/refund.
- `AppDbContextModelSnapshot.cs` phản ánh đúng các conversion string (`Order` :547-577, `OrderLog` :624-662, `StockLog` :1216-1219, `ReturnRequest` :1128-1131, `PurchaseOrder` :1039-1042).

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Nhập giá VND số nguyên | Format `N0`/vi-VN | API trả `long` | `OrderMath` clamp 0–100, decimal | Cột INTEGER; enum TEXT |

Bằng chứng [Verified]:
- Enum→string: `AppDbContext.cs:85-88, 131-134, 259, 271, 312`; DB thực `Orders.Status` = `'Pending'/'Confirmed'/...`, `PaymentMethods` = `'COD'/'BankTransfer'/'MoMo'`, `StockLogs.Type` = `'Sale'/'CancelReturn'/'Import'`.
- Không có cột `decimal`/`REAL` tiền tệ trong snapshot; mọi Total/DiscountedTotal/ShippingFee/UnitPrice là `INTEGER` (`AppDbContextModelSnapshot.cs:526-579, 606-607`).
- JSON đọc có try/catch ở `Views/Home/Index.cshtml:13-17`, `Views/Products/Details.cshtml:33-36`, `CompareController.cs:47-61`; `ReturnRequest.ItemsJson` parse try/catch (`Controllers/ReturnsController.cs:25-29`).
- Giới hạn đã biết: `ProductsController.Edit` gán `TechSpecsJson` trực tiếp (`ProductsController.cs:351`) không validate JSON; `AddReview` không kiểm tra độ dài `Comment` (DB metadata 1000) → xem [[ISSUE-DB-016_length-limits-not-enforced]].

## Consistency verdict
**Nhất quán** cho enum/money/JSON storage ([Verified]). Không có issue riêng cho phần persistence; chỉ còn gap validation JSON/độ dài ở app layer.

## Gaps/edge cases
- `Product.TechSpecsJson` có thể lưu chuỗi không phải JSON; các consumer hiện đều try/catch nên giảm thiểu 500, nhưng dữ liệu bẩn và API `/api/products/{id}` trả raw string.
- SQLite không cưỡng chế `HasMaxLength`; xem BR-DB-10.

## Linked issues
- (Không có issue riêng cho enum/money/JSON) — liên quan [[ISSUE-DB-016_length-limits-not-enforced]].

## Evidence
`AppDbContext.cs:61, 84-89, 130-135, 259, 271, 312`, `AppDbContextModelSnapshot.cs:526-579, 624-662, 1039-1042, 1216-1219`, `OrderMath.cs:8-30`, live DB query kết quả enum text — [Verified].
