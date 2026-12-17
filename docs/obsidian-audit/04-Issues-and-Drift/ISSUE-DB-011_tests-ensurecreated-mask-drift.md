---
id: ISSUE-DB-011
type: issue
severity: Medium
status: open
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
