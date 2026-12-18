---
id: ISSUE-DB-010
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 99ca876
source_files:
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.db
  - TaiNgheVN.Web/TaiNgheVN.db
tags:
  - audit/db
  - db/config
  - db/migrations
---

# ISSUE-DB-010 — Connection string tương đối + nhiều file DB cùng tên: DB gốc thiếu migration và lệch dữ liệu

## Summary
`ConnectionStrings:DefaultConnection = "Data Source=TaiNgheVN.db"` là đường dẫn tương đối theo CWD. Repo chứa cả `TaiNgheVN.db` ở gốc và `TaiNgheVN.Web/TaiNgheVN.db` (+ `.e2e-backup`), với schema/dữ liệu khác nhau: file gốc thiếu 2 migration cuối và thiếu cột mới của Orders/Coupons/UserCartItems index.

## Severity rationale
Medium: chạy app/tool từ CWD khác (root, scripts, test host) sẽ mở nhầm DB cũ; `Migrate()` sẽ tự nâng schema nhưng kèm seed rewrite ([[ISSUE-DB-001_nondeterministic-seed-migration-churn]]) và dữ liệu khác nhau giữa môi trường; dễ backup/restore nhầm file.

## Evidence
- `TaiNgheVN.Web/appsettings.json`: `"DefaultConnection": "Data Source=TaiNgheVN.db"` — [Verified].
- `TaiNgheVN.Web/Program.cs:336` `db.Database.Migrate()`; `:38` `UseSqlite(connectionString, ...)` — [Verified].
- Query read-only `__EFMigrationsHistory`: `TaiNgheVN.db` gốc có 9 migration (dừng ở `20261027084435_AddRmaAndChat`); `TaiNgheVN.Web/TaiNgheVN.db` có 11 migration (gồm `20261216154458_UpdateUserCartItemUniqueIndex`, `20261217030400_AddOrderShippingFeeAndCouponMaxDiscount`) — [Verified].
- Schema: `TaiNgheVN.db` gốc `Orders` không có `CouponDiscountAmount/MembershipDiscountAmount/ShippingFee`; `Coupons` không có `MaxDiscountAmount` — [Verified].
- Dữ liệu: root DB Orders=100, Products=56; Web DB Orders=148, Products=113; Products 1–6 stamps khác nhau (root 2026-10-27, Web 2026-12-17) — [Verified].
- `TaiNgheVN.Web/TaiNgheVN.db.e2e-backup` tồn tại thêm — [Verified].
- Việc CWD thực tế khi chạy `dotnet run`/`dotnet TaiNgheVN.Web.dll`/scripts là gì chưa kiểm chứng trong audit này — [Unverified/Assumed] (chỉ thấy cấu hình tương đối và 2 DB khác nhau).

## Expected vs Actual
- Expected: một đường dẫn DB tuyệt đối/cấu hình qua env, file DB canonical duy nhất; mọi bản sao khác nằm ngoài repo hoặc rõ ràng là backup.
- Actual: 2 file DB cùng tên khác thư mục, schema/dữ liệu lệch; đường dẫn tương đối khiến file được chọn phụ thuộc CWD.

## Failure scenario & impact
Chạy app với CWD = repo root (ví dụ `dotnet TaiNgheVN.Web/bin/Debug/net8.0/TaiNgheVN.Web.dll`) → mở `TaiNgheVN.db` gốc, thiếu 2 migration; `Migrate()` chạy cũ lên file gốc và thực thi `UpdateData` seed Products 1–6. Dữ liệu dev/test nhìn thấy 100 đơn thay vì 148; cột mới chỉ có sau migrate; e2e/backup có thể copy nhầm file cũ.

## Drift dimension
Architecture/SSOT/state sync + Edge cases/data integrity (migration vs database artifact).

## Recommended fix
- Đặt đường dẫn tuyệt đối qua env (`ConnectionStrings__DefaultConnection`), hoặc resolve relative theo `ContentRootPath` một cách tường minh; bỏ DB gốc khỏi repo hoặc đổi tên rõ ràng `backup/`.
- Xóa/đồng bộ `TaiNgheVN.db` gốc và `.e2e-backup` khỏi working tree; thêm vào `.gitignore` trừ DB seed canonical nếu chủ đích.
- Document lệnh chạy chuẩn (Docker đã dùng `/app/data/TaiNgheVN.db` — `Dockerfile:31-32`, `docker-compose.yml`).

## Verification steps
1. Chạy app từ 2 CWD khác nhau và log `db.Database.GetDbConnection().DataSource` → phải cùng một đường dẫn tuyệt đối.
2. So sánh `__EFMigrationsHistory` và cột schema giữa các môi trường.
3. `git status` không còn file DB rời rạc ngoài canonical/backup được quản lý.

## Links
- Source rule: [[BR-DB-01_schema-migration-seed-parity]]
- Liên quan: [[ISSUE-DB-001_nondeterministic-seed-migration-churn]], [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]

## Fix Verification
- **Status:** fixed (wave 9) · **fix_commit:** `99ca876` · **red_commit:** `6552399` · **baseline:** `1964904` (branch `fix/db-conn`, worktree `fix-db-conn`) · **merge HEAD:** `e81a3ea`.
- **Root cause:** `ConnectionStrings:DefaultConnection='Data Source=TaiNgheVN.db'` truyền raw cho `UseSqlite` và resolve theo process CWD; content root ASP.NET cũng mặc định CWD nên chạy từ repo root vs `TaiNgheVN.Web` chọn/tạo file DB khác nhau (root DB stale 9 migrations vs Web DB canonical) hoặc không load được appsettings; thiếu connection string âm thầm mở SQLite transient DB rồi fail khó hiểu.
- **Fix tóm tắt:** pin `WebApplicationOptions.ContentRootPath` deterministically từ assembly location của Web (source layout → project dir qua `*.csproj` ancestor; publish → app base dir; tôn trọng `ASPNETCORE_CONTENTROOT`/`--contentRoot`) để appsettings/wwwroot/vn-locations độc lập CWD; thêm `DatabaseConnectionResolver` (mới) resolve relative `Data Source` theo app root, giữ absolute/`:memory:`/`file:` + connection options (`DefaultTimeout`), fail-fast `InvalidOperationException` khi thiếu/blank/invalid/empty DataSource, log absolute DataSource lúc startup (`[Database] SQLite Data Source: ...`); `appsettings.json` thêm note; `scripts/e2e-commerce-regression.py` bỏ path cứng `E:` → env `TAINGHEVN_DB` hoặc path relative `__file__`; cập nhật README/PROJECT_CONTEXT/PROJECT_OVERVIEW/test-plan; không đổi migration/model/snapshot.
- **Files changed (9):** `TaiNgheVN.Web/Services/DatabaseConnectionResolver.cs` (mới), `TaiNgheVN.Web/Program.cs`, `TaiNgheVN.Web/appsettings.json`, `TaiNgheVN.Tests/AuditFix_ISSUE-DB-010_Tests.cs` (mới), `README.md`, `PROJECT_CONTEXT.md`, `PROJECT_OVERVIEW.md`, `test-plan.md`, `scripts/e2e-commerce-regression.py`.
- **Commands + raw result:**
  - Red `6552399` (chỉ thêm test file) — targeted `AuditFix_ISSUE_DB_010` → Failed 3, Passed 0, Total 3 (host test: canonical `TaiNgheVN.Web/audit-db010-*.db` thiếu vì baseline tạo bản sao ở repo-root CWD; 2 resolver test: `DatabaseConnectionResolver` không tồn tại); red rerun độc lập seq 478 → Failed 3/Total 3.
  - Targeted (worktree, real Production host spawn từ repo-root + arbitrary CWD + real SQLite Migrate) → Total 3, Passed 3, Failed 0, Skipped 0; chạy từ CWD `%TEMP%\opencode` → 3/3 EXIT 0.
  - Manual CWD-variation probe: launch built Web DLL từ CWD repo-root và temp CWD → healthy, log `Data Source = ...\TaiNgheVN.Web\probe-*.db`, không tạo file ở root/Web/arbitrary CWD; SHA256+mtime `TaiNgheVN.db` root và `TaiNgheVN.Web/TaiNgheVN.db` không đổi.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 623, Failed 0, Skipped 0, Total 623; `has-pending-model-changes` EXIT 0.
  - Integrator wave 9 (seq 482, HEAD `e81a3ea`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 673, Failed: 0, Skipped: 0, Total: 673`; 18 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 7 pending deploy migrations.
- **Gate confirmations:** prover-dbconn PASS (seq 478) · critic-7 PASS (seq 480) · integrator-4 wave 9 PASS (seq 482) · coordinator duyệt (seq 483).
- **Residual (non-blocking):** root stale `E:\project\TaiNgheShopVN\TaiNgheVN.db` và `TaiNgheVN.Web/TaiNgheVN.db.e2e-backup` vẫn tồn tại trên disk main checkout (untracked/gitignored; fix chỉ đảm bảo không bao giờ chọn từ CWD nào; docs hướng dẫn tự xóa/move); `ResolveApplicationRoot` match mọi ancestor `*.csproj` (publish đặt dưới project dir khác có thể chọn nhầm; Docker override absolute `/app/data/TaiNgheVN.db` nên an toàn); host test tạo DB tạm `audit-db010-*.db` trong `TaiNgheVN.Web` rồi xóa trong finally (crash có thể để lại file ignored); startup log in absolute SQLite path ra console (intended, info nhẹ); explicit `--contentRoot`/`ASPNETCORE_CONTENTROOT` chỉ đổi content root, relative DB vẫn anchor theo app root; Windows drive-relative `C:foo.db` và `file:foo.db` không normalize (edge operator config); test dùng reflection để compile trên red; host test phụ thuộc built DLL trong `bin/<config>/net8.0` + spawn child process (nặng nhẹ).
