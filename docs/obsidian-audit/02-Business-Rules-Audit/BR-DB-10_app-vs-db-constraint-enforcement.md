---
id: BR-DB-10
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/db
  - db/constraints
  - db/validation
---

# BR-DB-10 — Ràng buộc DB (unique/index/length) và invariant app phải khớp nhau ở mọi write path

## Rule statement
Khi schema định nghĩa unique index/length/invariant (ví dụ unique `(UserCartId, ProductId, VariantId)`, một địa chỉ mặc định/user, `HasMaxLength`), mọi write path app phải tôn trọng cùng ngữ nghĩa; SQLite bỏ qua độ dài khai báo nên app layer phải validate tường minh nếu muốn giữ contract.

## Source of truth
- Unique cart: `AppDbContext.cs:236-239`; migration `20261216154458_UpdateUserCartItemUniqueIndex.cs:60-63, 116-120` tạo `IX_UserCartItems_UserCartId_ProductId_VariantId`.
- Address: `AppDbContext.cs:294-302` chỉ index `UserId` (không unique default); `AddressesController.cs:34-123`.
- Length: `ReturnRequest.Reason` max 500 (`AppDbContext.cs:310`); `Review.Comment` max 1000 (`:168`); `ChatMessage.RoomId/SenderName/Message` (`:322-324`).

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Cart thêm biến thể khác của cùng SP | JS gọi `/Cart/AddJson` | — | `CartController.RemoveConflictingVariant` xóa variant cũ (`:119-125, 195, 348, 413`); `DbCartService` lại cho phép nhiều variant (`ProductionHardeningTests.cs:124`) | Unique index đã gồm `VariantId` → DB cho phép nhiều variant/SP |
| Addresses checkbox "Đặt làm mặc định" | Checkbox post | — | Edit chỉ set true, không unset (`AddressesController.cs:86-90`); Create/SetDefault đọc-rồi-ghi | Không unique filtered index `WHERE IsDefault=1` |
| RMA reason textarea không maxlength | — | — | Chỉ check min 10 (`Controllers/ReturnsController.cs:71`) | SQLite không cưỡng chế `HasMaxLength(500)` |

Bằng chứng [Verified]:
- Stale comment trong `CartController.cs:115-117` nói unique `(UserId, ProductId)`, trái với migration/index hiện tại và `DbCartService` (match `ProductId + VariantId`).
- Live DB hiện không có address nào >1 default; lỗi là race/invariant gap tiềm ẩn, chưa xảy ra [Verified code + live].
- `ReturnRequest.Reason`/`Review.Comment` live hiện ngắn (<500/<1000) nhưng write path không chặn dữ liệu vượt.

## Consistency verdict
**Không nhất quán** — cart controller đi ngược schema hiện hành; default-address và độ dài chỉ dựa vào logic không atomic/không tồn tại ở DB ([Verified]).

## Gaps/edge cases
- `DbCartService.AddItemDb`/`GetOrCreateDbCart` dùng check-then-insert; hai request đồng thời có thể ném unique violation (không retry) — chưa thấy catch.
- Nếu chuyển sang provider khác SQLite (hiện `Program.cs:26-30` chặn provider khác) các cột vượt length sẽ lỗi insert.

## Linked issues
- [[ISSUE-DB-014_cart-variant-conflict-drift]]
- [[ISSUE-DB-015_address-default-invariant-gap]]
- [[ISSUE-DB-016_length-limits-not-enforced]]

## Evidence
`AppDbContext.cs:168, 236-239, 294-302, 310, 322-324`, `20261216154458_UpdateUserCartItemUniqueIndex.cs:60-63, 116-120`, `CartController.cs:115-125, 195, 348, 413`, `AddressesController.cs:52-57, 86-90, 104`, `Controllers/ReturnsController.cs:71`, `ProductsController.cs:134-166` — [Verified].
