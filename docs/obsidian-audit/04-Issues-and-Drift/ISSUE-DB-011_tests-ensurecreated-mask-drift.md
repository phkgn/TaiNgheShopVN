---
id: ISSUE-DB-011
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 84899cf
source_files:
  - TaiNgheVN.Tests/ProductionHardeningTests.cs
  - TaiNgheVN.Tests/SwarmHardeningTests.cs
  - TaiNgheVN.Tests/Phase2FixTests.cs
tags:
  - audit/db
  - db/tests
  - db/migrations
---

# ISSUE-DB-011 — Test dùng `EnsureCreated()` trên model hiện tại, không chạy migrations/snapshot → che drift

## Summary
Các test DB dùng `SqliteConnection("DataSource=:memory:")` + `db.Database.EnsureCreated()`. `EnsureCreated` dựng schema trực tiếp từ model runtime (và tự chèn seed `HasData`), bỏ qua toàn bộ thư mục `Migrations` và `AppDbContextModelSnapshot`. Vì vậy test luôn xanh dù migration/snapshot lệch, seed churn, hoặc DB artifact thiếu migration. Ngoài ra test multi-variant chỉ test `DbCartService`, không test `CartController`.

## Severity rationale
Medium: làm suy yếu toàn bộ bằng chứng "tests pass"; các lỗi High ở trên (001, 009, 014) lọt qua test suite.

## Evidence
- `ProductionHardeningTests.cs:32-55`: `CreateIdentitySqliteEnv()` mở `:memory:`, `AddDbContext(...UseSqlite(connection))`, `db.Database.EnsureCreated()` dòng 55 — [Verified].
- `SwarmHardeningTests.cs:64-72`: `CreateSqliteDb()` tương tự, `EnsureCreated()` dòng 72 — [Verified].
- Không có test nào gọi `Database.Migrate()` hoặc so sánh `AppDbContextModelSnapshot`; grep `Migrate(` trong `TaiNgheVN.Tests` = 0 kết quả — [Verified].
- `ProductionHardeningTests.cs:124` `DbCartService_AllowsMultipleVariantsOfSameProductInCart` test `DbCartService` thành công, trong khi `CartController.cs:119-125, 195, 348, 413` vẫn xóa variant xung đột ([[ISSUE-DB-014_cart-variant-conflict-drift]]) — [Verified].
- `ProductionHardeningTests.cs:155` test điểm gọi `UpdateStatus` tuần tự 2 lần (không concurrent) → không phát hiện lost-update điểm ([[ISSUE-DB-017_membership-points-lost-update]]) — [Verified].
- `AdminUpdateStatus` test truyền `null!` cho `IHubContext` (`ProductionHardeningTests.cs` tạo controller) — chỉ chạy được vì test không gọi Notify; không test hành vi concurrent — [Verified].

## Expected vs Actual
- Expected: có test dựng DB bằng `Migrate()` (hoặc so sánh `EnsureCreated` schema vs migrations) và test controller end-to-end cho cart/returns/PO; test race cho approve/points.
- Actual: toàn bộ test DB dùng `EnsureCreated`; không test migration parity; test cart chỉ ở service.

## Failure scenario & impact
Thêm migration mới có thể sai/thiếu cột hoặc seed `UpdateData` rewrite dữ liệu; test vẫn pass vì `EnsureCreated` dùng model mới. Khi deploy `Migrate()` mới lộ lỗi. CartController và Returns/PO race cũng không có test nên regression không bị phát hiện.

## Drift dimension
Architecture/SSOT/state sync (test harness vs production schema) + Edge cases.

## Recommended fix
- Thêm test fixture dựng DB từ `db.Database.Migrate()` trên file SQLite tạm, so sánh schema/`__EFMigrationsHistory`; test `dotnet ef migrations has-pending-model-changes` trong CI.
- Thêm test controller/integration cho `CartController.AddJson` với 2 variant, `ReturnsController.Approve` concurrent, `CompletePO` concurrent, `OrderRepository.GetAllAsync` qua interface.
- Với race test, dùng 2 `DbContext`/2 kết nối SQLite file (không `:memory:` share) để mô phỏng giao dịch đồng thời.

## Verification steps
1. Chạy test mới `Migrations_ApplyCleanly_And_MatchModel` từ DB rỗng → pass và schema khớp snapshot.
2. Test CartController Add variant 1 rồi variant 2 → cả 2 còn trong giỏ (hiện fail).
3. Test approve 2 lần đồng thời → chỉ 1 lần restock/refund.

## Links
- Source rule: [[BR-DB-01_schema-migration-seed-parity]]
- Liên quan: [[BR-DB-10_app-vs-db-constraint-enforcement]], [[ISSUE-DB-001_nondeterministic-seed-migration-churn]], [[ISSUE-DB-014_cart-variant-conflict-drift]]

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `84899cf` · **red_commit:** `7cc305d` · **baseline:** `a1c3bd6` (branch `fix-db-testmigrate`, worktree `fix-db-testmigrate`) · **merge HEAD:** `422ea41`.
- **Root cause:** tất cả test harness tạo schema SQLite bằng `Database.EnsureCreated()` từ runtime model, bỏ qua Migrations + `AppDbContextModelSnapshot`, để `__EFMigrationsHistory` rỗng → drift migration/model/seed bị che và path production `Migrate()` không được test nào chạy.
- **Fix tóm tắt (test-only, không sửa production/migration/model/snapshot):** đổi toàn bộ 19 site `EnsureCreated()/EnsureCreatedAsync()` sang `Migrate()/MigrateAsync()` trên connection SQLite mở sẵn (17 sync + 2 async) trong các harness `ProductionHardeningTests`, `SwarmHardeningTests` và các AuditFix test (ADMIN-001/004/012/015, AUTH-001/002, CART-001, CATALOG-001/002, MSG-001/002, ORDER-001, PAYMENT-001/002/003, RMA-003, STOCK-002); thêm `AuditFix_ISSUE-DB-011_Tests.cs`: source guard cấm `EnsureCreated` trong `TaiNgheVN.Tests/*.cs`, reflection test xác nhận harness Production/Swarm áp dụng đủ migrations, và parity test dùng temp-file SQLite thật (`MigrateAsync` áp dụng 15 migrations, snapshot vs runtime model differ rỗng, table parity, re-migrate idempotent, cleanup `.db/-shm/-wal`).
- **Files changed (20, all `TaiNgheVN.Tests/`):** `AuditFix_ISSUE-DB-011_Tests.cs` (mới) + 19 harness files đổi 1 dòng mỗi file (`ProductionHardeningTests.cs`, `SwarmHardeningTests.cs`, `AuditFix_ISSUE-ADMIN-001/004/012/015_Tests.cs`, `AUTH-001/002`, `CART-001`, `CATALOG-001/002`, `MSG-001/002`, `ORDER-001`, `PAYMENT-001/002/003`, `RMA-003`, `STOCK-002`).
- **Commands + raw result:**
  - Red `7cc305d` (chỉ thêm test file) — targeted `AuditFix_ISSUE_DB_011` → Total 4, Passed 1, **Failed 3** (guard liệt kê 19 offender; `ProductionHardening_Harness_BuildsDatabaseFromMigrations` và `SwarmHardening_Harness...` Assert.NotEmpty fail vì applied migrations rỗng); red rerun độc lập (export `7cc305d`) → 3 failed / 1 passed.
  - Targeted (worktree) → Total 4, Passed 4, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 509, Failed 0, Skipped 0, Total 509 (chạy 2 lần ổn định, ~38-44s do replay migrations); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 15/15 rồi no-op.
  - Integrator wave 7C PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532` — guard `TestHarnesses_DoNotUseEnsureCreated_ThatSkipsMigrations` PASS (trước đó FAIL seq 353 khi 3 test mới của 7C còn dùng `EnsureCreated`, đã rework `cae32e0/9b18139/5ac9d2f`); 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-dbtests PASS (seq 338) · critic-8 PASS (seq 342) · integrator-4 wave 7C PASS (seq 364) · coordinator duyệt (seq 366).
- **Residual (non-blocking):** full suite chậm hơn ~26s → ~40s do mỗi harness in-memory replay 15 migrations (chi phí chấp nhận của fix; cần theo dõi CI timeout khi migrations tăng); guard chỉ scan top-level `TaiNgheVN.Tests/*.cs` (subfolder tương lai sẽ không bị quét) và match cả comment/string (false-positive nhẹ), không guard production (hiện không có `EnsureCreated` ngoài test); parity test so schema qua `IMigrationsModelDiffer` + table names, không assert column-level SQL riêng ngoài model differ; khuyến nghị test cart/race bổ sung thuộc sibling issues (DB-014/DB-017) không claimed ở đây; 2 async harness giờ `await MigrateAsync` (behavior không đổi); 19 file test giờ dùng `Migrate`/`MigrateAsync` nên thời gian test dài hơn.
