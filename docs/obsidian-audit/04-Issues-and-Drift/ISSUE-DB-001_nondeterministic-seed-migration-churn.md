---
id: ISSUE-DB-001
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 12e47d8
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

## Fix Verification
- **Status:** fixed (wave 5) · **fix_commit:** `12e47d8` · **red_commit:** `7ffecbc` · **baseline:** `0304a7b` (branch `fix/db-seed`).
- **Files changed:** `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` (`Product.HasData`: set tường minh `ConcurrencyStamp` + `CreatedDate` constants khớp `AppDbContextModelSnapshot`; `ProductVariant.HasData`: set tường minh `PriceType="fixed"` khớp snapshot; runtime defaults của entity giữ nguyên), `TaiNgheVN.Tests/AuditFix_ISSUE-DB-001_Tests.cs` (mới, 3 case: determinism 2 independent model builds; model vs snapshot diff rỗng; fresh SQLite migrate + re-migrate stable). Không thêm migration mới, không sửa migration/snapshot lịch sử, không có `UpdateData` mới.
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_DB_001` → Total 3, Passed 3, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Failed 0, Passed 394, Skipped 0, Total 394.
  - `dotnet ef migrations has-pending-model-changes --no-build` (worktree) → "No changes have been made to the model since the last migration." EXIT 0.
  - Fresh temp SQLite `database update` 2 lần → lần 1 EXIT 0 (12 migrations applied), lần 2 EXIT 0 "already up to date"; Products 1–6 stamps/CreatedDate và ProductVariants 1–12 `PriceType='fixed'` khớp snapshot/model.
  - Integrator wave 5 (seq 221, HEAD `c2ffb75`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 420, Failed: 0, Skipped: 0, Total: 420`; `has-pending-model-changes` EXIT 0; same 12 migrations coherent; probe migration mới có 0 operations (seed drift đã đóng).
- **Gate confirmations:** prover-db PASS (seq 209) · critic-3 PASS (seq 211) · integrator-2 wave 5 PASS (seq 221).
- **Residual (non-blocking):** migration lịch sử đã apply vẫn chứa `UpdateData` cũ (immutable, không sửa lịch sử); fresh DB vẫn chạy các vòng seed `UpdateData` cũ rồi hội tụ về snapshot literals; seed `ConcurrencyStamp` constants dùng chung mọi cài đặt (ProductsController rotate khi lưu); không có migration mới đánh dấu thay đổi (snapshot parity đã khôi phục); test determinism chỉ so 2 model builds trong cùng process.
