---
id: BR-DB-01
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs
  - TaiNgheVN.Infrastructure/Migrations/20261217030400_AddOrderShippingFeeAndCouponMaxDiscount.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/db
  - db/schema
  - db/migrations
---

# BR-DB-01 — Schema, migration, snapshot và seed phải đồng bộ, deterministic

## Rule statement
`AppDbContext.OnModelCreating` + entity là nguồn chuẩn (SSOT). `Migrations` + `AppDbContextModelSnapshot` phải phản ánh đúng model; dữ liệu `HasData` phải deterministic để không sinh pending model changes và không ghi đè dữ liệu thật khi `Migrate()`. Chỉ tồn tại một DB artifact khớp connection string đang chạy.

## Source of truth
- Model/seed: `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` (OnModelCreating 33–434).
- Runtime migrate: `TaiNgheVN.Web/Program.cs:336` (`db.Database.Migrate()`), `:340` PRAGMA, `:344` seed.
- Snapshot: `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`.

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| N/A | N/A | N/A | `Program.cs:336-344` chạy Migrate + seed mỗi lần start | Model ↔ snapshot lệch do seed động; 2 file DB cùng tên khác thư mục |

Bằng chứng:
- `Product.cs:43` `ConcurrencyStamp = Guid.NewGuid().ToString()`, `:45` `CreatedDate = DateTime.UtcNow`; `AppDbContext.cs:338-419` `HasData` dựng `Product`/`ProductVariant` từ các initializer này.
- Snapshot đóng băng GUID/timestamp cụ thể (`AppDbContextModelSnapshot.cs:725-726`); mọi migration sau InitFull đều có 12 `UpdateData` ghi lại `ConcurrencyStamp`/`CreatedDate` cho Products 1–6 (ví dụ `20261217030400_...cs:42-160`, `20261216154458_...cs:18-116`).
- DB thực `TaiNgheVN.Web/TaiNgheVN.db`: Products 1–6 có stamp/`CreatedDate` đúng bằng giá trị migration `20261217030400` (2026-12-17 03:03:59), chứng minh migration đã ghi đè dữ liệu seed trong DB chạy thật.
- `TaiNgheVN.Web/appsettings.json` dùng `Data Source=TaiNgheVN.db` tương đối; tồn tại cả `TaiNgheVN.db` (gốc, thiếu 2 migration cuối) và `TaiNgheVN.Web/TaiNgheVN.db` (đủ 11 migration).

## Consistency verdict
**Không nhất quán** — seed không deterministic ([Verified]) và DB artifact bị phân mảnh ([Verified]).

## Gaps/edge cases
- Mỗi lần build model (đặc biệt `dotnet ef migrations add`) sinh GUID/timestamp mới → luôn có pending model changes dù schema không đổi.
- `Migrate()` ở DB thật chạy `UPDATE Products ... ConcurrencyStamp=.../CreatedDate=...` cho seed products, phá optimistic concurrency của form đang mở và sửa `CreatedDate`.
- Tests dùng `EnsureCreated()` không đi qua migrations nên không phát hiện drift (xem [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]).

## Linked issues
- [[ISSUE-DB-001_nondeterministic-seed-migration-churn]]
- [[ISSUE-DB-010_relative-connection-duplicate-db-drift]]
- [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]

## Evidence
`AppDbContext.cs:338-419`, `Product.cs:43-45`, `20261217030400_AddOrderShippingFeeAndCouponMaxDiscount.cs:42-160`, `AppDbContextModelSnapshot.cs:725-742` — [Verified].
