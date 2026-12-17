---
id: ISSUE-DB-010
type: issue
severity: Medium
status: open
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
