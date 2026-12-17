---
id: BR-DB-08
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Infrastructure/Data/ExtendedCatalogSeed.cs
tags:
  - audit/db
  - db/seed
  - db/demo
---

# BR-DB-08 — Seed/demo data phải idempotent và nhất quán nghiệp vụ với dữ liệu vận hành

## Rule statement
Seeder (kể cả demo Development) phải: (1) chạy lại không nhân đôi/nhảy số; (2) dữ liệu tạo ra phải thỏa invariant của hệ thống: đơn bán trừ kho + có StockLog, RMA Approved/Completed phải hoàn kho/thu điểm, `TimesUsed` khớp Orders, snapshot cột mới có giá trị.

## Source of truth
- `TaiNgheVN.Web/Program.cs:644-657`: gọi `SeedExtendedCatalogAsync`, `SeedRealProductImagesAsync`, `SeedProductImagesAsync`, `SeedSampleAdminLogsAsync`, `DemoDataSeeder.SeedAsync` (chỉ Development trừ catalog theo config `Seed:EnableCatalogSeed`).
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs`: entry `SeedAsync` `:113-133`; `EnsureOrdersAsync` `:261-391`; `EnsureReturnsAsync` `:456-507`; `EnsureCouponsAsync` `:991-1022`.

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Dashboard/Reports hiển thị số liệu demo | — | API đọc cùng DB | Program seed lúc startup | Orders demo 100 đơn không có StockLog tương ứng; Returns demo không liên kết kho; seed dùng `UtcNow` mỗi lần chạy |

Bằng chứng [Verified]:
- `EnsureOrdersAsync` tạo 100 orders + items và `SaveChanges` (`:295-383`) nhưng không gọi `StockService`/không trừ `Product.Stock`/`ProductVariant.Stock`, không tạo `StockLog`.
- `EnsureReturnsAsync` seed status `Approved/Completed` với `RefundAmount = item.UnitPrice` (`:491-503`) nhưng không hoàn kho, không trừ điểm, không StockLog; không dùng giá đã giảm như `OrderMath.RefundAmount`.
- `EnsureOrdersAsync` không set `MembershipDiscountAmount/CouponDiscountAmount/ShippingFee` (mặc định 0) dù tính giảm giá — legacy fallback `OrderMath.Effective*` che phần nào.
- Chạy lại: `EnsureOrdersAsync` idempotent theo `AnyAsync` (`:264`); `EnsureCouponsAsync` hardcode `TimesUsed` (xem [[ISSUE-DB-018_coupon-timesused-counter-drift]]).
- `SeedRealProductImagesAsync`/`SeedExtendedCatalogAsync` chạy mỗi lần start ở Development, có thể ghi đè `ImageUrl`/`CategoryId` của sản phẩm đã chỉnh tay (`Program.cs` seed block, `ExtendedCatalogSeed.cs`).

## Consistency verdict
**Không nhất quán** — dữ liệu demo vi phạm invariant kho/RMA/counter ([Verified]).

## Gaps/edge cases
- `DemoDataSeeder` chỉ chạy Development (`Program.cs:652-657`), nên rủi ro production thấp; nhưng DB dev dùng để test/report sẽ hiểu sai tồn kho/công nợ.
- `SeedExtendedCatalogAsync` lưu từng bước nhiều `SaveChanges` không transaction → crash giữa chừng để lại product thiếu variant; lần sau thấy Name tồn tại nên bỏ qua, không tự sửa ([Unverified/Assumed] do chưa có test crash).

## Linked issues
- [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]
- [[ISSUE-DB-018_coupon-timesused-counter-drift]]

## Evidence
`DemoDataSeeder.cs:261-391, 456-507, 991-1022`, `Program.cs:336-344, 644-657`, live DB: `StockLogs` không có log cho 100 đơn demo ban đầu — [Verified].
