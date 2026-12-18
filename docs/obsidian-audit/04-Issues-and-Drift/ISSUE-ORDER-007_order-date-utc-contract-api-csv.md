---
id: ISSUE-ORDER-007
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Core/Entities/Order.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/order
  - audit/issue
  - dimension/cross-layer
  - dimension/data-integrity
---

# ISSUE-ORDER-007 — `OrderDate` trả ra API và CSV là UTC thô (`Kind=Unspecified`, không Z/offset) trong khi web hiển thị giờ địa phương

## Summary
`Order.OrderDate` được ghi bằng `DateTime.UtcNow` (`CheckoutController.cs:256`), nhưng SQLite/EF materialize `DateTime` với `Kind=Unspecified` (chính comment trong `DateTimeExtensions.cs:3-5`). Các view web chuẩn hóa qua `ToLocalFromUtc()`; riêng API mobile `OrdersApiController.Mine/Details` serialize `o.OrderDate` thô (`38`, `57`) → JSON không có `Z`/offset, client dễ hiểu là giờ địa phương; `Admin/Orders/ExportCsv` cũng format `o.OrderDate.ToString("yyyy-MM-dd HH:mm")` thô (`OrdersController.cs:279`) trong khi UI/list hiển thị `ToLocalFromUtc()`.

## Severity rationale
Low: lệch hiển thị thời gian (7 giờ ở VN) ở API/CSV, có thể gây hiểu nhầm ngày đặt hàng/đối soát/ngày giao; không ảnh hưởng tính toán lưu trữ hay bảo mật. Ảnh hưởng báo cáo vận hành dùng CSV.

## Evidence (`[Verified]`)
- `TaiNgheVN.Core/Entities/Order.cs:9` — `OrderDate = DateTime.UtcNow;` (UTC).
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:256` — tạo đơn `OrderDate = DateTime.UtcNow`.
- `TaiNgheVN.Core/Utils/DateTimeExtensions.cs:3-19` — comment: "SQLite lưu DateTime dạng UTC nhưng EF materialize Kind=Unspecified"; helper `AsUtc()`/`ToLocalFromUtc()` tồn tại để chuẩn hóa.
- `TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs:38` (`o.OrderDate` trong `Mine`) và `:57` (`o.OrderDate` trong `Details`) — trả trực tiếp, không `.AsUtc()`/`DateTime.SpecifyKind(..., Utc)`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:279` — CSV: `o.OrderDate.ToString("yyyy-MM-dd HH:mm")` (UTC thô) trong khi UI dùng `ToLocalFromUtc()` (`Areas/Admin/Views/Orders/Index.cshtml:76`, `Details.cshtml:65,299`).
- Cùng file `OrdersController.cs:213` (notifications) dùng `o.OrderDate.ToLocalFromUtc()` — bằng chứng nội bộ không nhất quán.

## Expected vs Actual
- **Expected**: JSON API trả thời điểm UTC rõ ràng (ISO-8601 có `Z`, ví dụ `DateTime.SpecifyKind(x, Utc)` hoặc `DateTimeOffset`) để client parse đúng; CSV/export dùng giờ địa phương thống nhất với UI hoặc ghi rõ cột UTC + offset.
- **Actual**: API trả chuỗi kiểu `"2026-12-17T09:00:00"` không múi giờ → client đoán local; CSV xuất 09:00 trong khi admin thấy 16:00 trên UI.

## Failure scenario & impact
1. Đơn đặt 2026-12-17 09:00 UTC (=16:00 VN).
2. Mobile app gọi `GET /api/orders` nhận `"orderDate":"2026-12-17T09:00:00"` → hiển thị 09:00 (lệch 7 giờ) hoặc parse sai theo timezone máy.
3. Admin xuất CSV đối soát: ngày/giờ đơn lệch 7 giờ so với danh sách trên web; lọc theo ngày cuối tháng có thể sang ngày khác.

## Drift dimension
- **Cross-layer contract (BE/API/CSV/UI)**
- **Data/timezone consistency**

## Recommended fix
- Trong `OrdersApiController` (và các DTO trả ngày): chuẩn hóa `o.OrderDate.AsUtc()` hoặc cấu hình `JsonSerializerOptions` converter cho `DateTime` UTC (`DateTime.SpecifyKind` khi đọc SQLite, hoặc dùng `DateTimeOffset`).
- `ExportCsv` dùng `o.OrderDate.ToLocalFromUtc().ToString("yyyy-MM-dd HH:mm")` (hoặc thêm cột UTC rõ ràng); rà soát các nơi format raw khác trong admin (`ReportsController`/`ReportExporter` nếu có).

## Verification steps
1. Gọi `GET /api/orders` với token hợp lệ → kiểm tra `orderDate` có `Z`/offset đúng UTC (hoặc local có offset).
2. So sánh CSV `Date` cột với `/Admin/Orders` cùng đơn → khớp giờ địa phương.
3. Thêm test serialize `Order` với `OrderDate` Kind=Unspecified → output có `Z`.

## Links
- [[FLOW-ORDER-03_order-views-and-api]]
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 24) · **fixed_commit:** `ca063d3` (DB-012) + verification test-only `01ab94c` · **baseline:** `d3ca73b` (branch `fix/order-007-verify`) · **integrator HEAD:** `f354e86`.
- **Root cause:** API trả `orderDate`/`paidAtUtc` raw (thiếu `Z`/Kind), CSV xuất ngày UTC thay vì store-local VN, Checkout ghi `OrderDate` không theo UTC `TimeProvider` → lệch múi giờ giữa API/CSV/views; symptom đã được `ca063d3` (DB-012) sửa trong base (as domino).
- **Fix tóm tắt:** xác nhận behavior đã fixed bởi DB-012 (`ca063d3`): `DateTimeExtensions.AsUtc/UtcToStoreLocal/ToLocalFromUtc` (fixed store TZ VN UTC+7); `OrdersApiController.Mine/Details` project `orderDate = o.OrderDate.AsUtc()`, `paidAtUtc = o.PaidAtUtc?.AsUtc()` (JSON `Z`); Admin `OrdersController.ExportCsv` format `o.OrderDate.UtcToStoreLocal().ToString("yyyy-MM-dd HH:mm")` + filename theo ngày local; `CheckoutController` ghi `OrderDate = nowUtc` từ `TimeProvider`; các view/notification/report khác convert store-local; worker chỉ thêm test-only verification commit `01ab94c` (không sửa product, không faked red).
- **Files changed (1, test-only):** `TaiNgheVN.Tests/AuditFix_ISSUE_ORDER-007_Tests.cs` (mới).
- **Commands + raw result:**
  - Verification test-only `01ab94c` (baseline `d3ca73b` đã có `ca063d3` ancestor) — targeted actual class `AuditFix_ISSUE_ORDER_007` (filter note hyphen) (worktree, real SQLite `MigrateAsync` + API/CSV/Checkout TimeProvider) → Total 8, Passed 8, Failed 0, Skipped 0; related 331/331 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1373, Failed 0, Skipped 0, Total 1373; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 24 (seq 963, HEAD `f354e86`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1387, Failed: 0, Skipped: 0, Total: 1387` (+22); 25 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 951) · critic-7 PASS (seq 956) · integrator-4 batch wave 24 PASS (seq 963) · coordinator duyệt (seq 965).
- **Resolved by:** [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (`ca063d3`).
- **Residual (non-blocking):** không có product change trong branch (verification-only); adjacent `PaymentStatus` raw `paidAtUtc` (khác endpoint) ghi nhận out-of-scope follow-up; test-only verification 8 fact (API Z, CSV store-local, Checkout TimeProvider, source scans); test class name `AuditFix_ISSUE_ORDER_007` dùng gạch dưới (filter `ORDER-007` không match); `OrderDate` lưu UTC (AsUtc normalize Unspecified) — provider khác giữ UTC.
