---
id: ISSUE-DB-001
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
  - TaiNgheVN.Infrastructure/Migrations/20261217030400_AddOrderShippingFeeAndCouponMaxDiscount.cs
  - TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs
tags:
  - audit/db
  - db/migrations
  - db/seed
---

# ISSUE-DB-001 — Seed `HasData` không deterministic gây migration churn và ghi đè dữ liệu thật

## Summary
`Product.ConcurrencyStamp` khởi tạo `Guid.NewGuid()` và `CreatedDate = DateTime.UtcNow`; các instance dùng trong `HasData` vì vậy sinh giá trị mới mỗi lần build model. Snapshot đóng băng giá trị cũ → mọi migration mới đều chứa `UpdateData` cho Products 1–6; `Migrate()` thực thi các UPDATE này trên DB thật, ghi đè `ConcurrencyStamp`/`CreatedDate`.

## Severity rationale
High: ảnh hưởng DB vận hành thật mỗi lần deploy migration (dữ liệu audit `CreatedDate` bị sửa, optimistic concurrency của form admin đang mở bị vô hiệu), đồng thời làm snapshot/migration luôn lệch model.

## Evidence
- `TaiNgheVN.Core/Entities/Product.cs:43` `ConcurrencyStamp = Guid.NewGuid().ToString()`, `:45` `CreatedDate = DateTime.UtcNow` — [Verified].
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:338-403` `Product.HasData` dùng object khởi tạo mặc định (không set stamp/CreatedDate tường minh) — [Verified].
- `AppDbContextModelSnapshot.cs:725-742` chứa GUID/timestamp cố định của lần build trước — [Verified].
- `20261217030400_AddOrderShippingFeeAndCouponMaxDiscount.cs:42-160` và `20261216154458_UpdateUserCartItemUniqueIndex.cs:18-120` mỗi file có 12 `UpdateData` cập nhật `ConcurrencyStamp`/`CreatedDate` của Products 1–6 — [Verified].
- Live `TaiNgheVN.Web/TaiNgheVN.db`: Products 1–6 `CreatedDate = 2026-12-17 03:03:59...`, stamps `a1ff3239-...`, `ab2ab781-...` trùng đúng giá trị migration `20261217030400`; DB gốc `TaiNgheVN.db` còn stamps cũ `2026-10-27` — [Verified].

## Expected vs Actual
- Expected: seed deterministic; migration mới không chứa `UpdateData` cho Product seed khi schema không đổi; dữ liệu Product thật không bị sửa bởi migration seed.
- Actual: mỗi migration sinh mới lại `UpdateData` Products 1–6; `db.Database.Migrate()` (`Program.cs:336`) chạy UPDATE đè stamp/CreatedDate.

## Failure scenario & impact
1) Admin mở form Edit Product 1 (hidden `ConcurrencyStamp` cũ từ `Views/Products/Edit.cshtml:24`). 2) Deploy migration mới → `Migrate()` đổi stamp DB. 3) Admin bấm Lưu → `ProductsController.cs:341` set `OriginalValue` stamp cũ, UPDATE `WHERE ConcurrencyStamp=old` không khớp → `DbUpdateConcurrencyException` dù không ai sửa sản phẩm đó. Đồng thời `CreatedDate` thật bị ghi đè, làm sai báo cáo "newest" (`ProductRepository.cs:108`).

## Drift dimension
Architecture/SSOT/state sync + Edge cases/data integrity (migration vs model/snapshot).

## Recommended fix
- Set giá trị seed tường minh, cố định cho `ConcurrencyStamp` và `CreatedDate` trong `HasData` (seed instance anonymous/initializer), hoặc dùng `ValueGeneratedNever` + hằng số; tránh `Guid.NewGuid()`/`DateTime.UtcNow` trong entity initializer áp dụng cho seed.
- Tạo migration baseline sửa seed tĩnh; từ đó `dotnet ef migrations has-pending-model-changes` phải sạch.

## Verification steps
1. Chạy `dotnet ef migrations has-pending-model-changes` (hoặc `migrations add Temp`) → không sinh `UpdateData`.
2. Chạy `Migrate()` hai lần liên tiếp trên DB copy → `ConcurrencyStamp`/`CreatedDate` Products 1–6 không đổi.
3. Test: dựng DB từ migrations, so sánh Product 1–6 rows trước/sau khi thêm migration rỗng.

## Links
- Source rule: [[BR-DB-01_schema-migration-seed-parity]]
- Liên quan: [[ISSUE-DB-010_relative-connection-duplicate-db-drift]], [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]
