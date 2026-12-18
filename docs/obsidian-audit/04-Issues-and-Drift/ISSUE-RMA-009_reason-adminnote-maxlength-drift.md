---
id: ISSUE-RMA-009
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 13832e2
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Views/Returns/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml
tags:
  - audit/rma
  - issue
  - validation-drift
---

# ISSUE-RMA-009 — Thiếu validate max length 500 cho Reason/AdminNote; SQLite không enforce nên dữ liệu vượt schema config vẫn lưu

## Summary
EF config quy định `Reason` và `AdminNote` tối đa 500 ký tự (`AppDbContext.cs:310-311`), nhưng không lớp nào kiểm tra upper bound: BE chỉ check `reason >= 10`, `adminNote` chỉ check non-whitespace, HTML input/textarea không có `maxlength`. SQLite lưu `TEXT` không enforce `maxLength` (chỉ là annotation) nên giá trị > 500 vẫn ghi thành công.

## Severity rationale
- **Low**: không ảnh hưởng logic hoàn tiền/kho; rủi ro khi migrate sang provider enforce length (SQL Server) hoặc khi hiển thị UI/audit log phình to; là contract drift schema vs validation.

## Evidence
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:310-311` — `e.Property(r => r.Reason).IsRequired().HasMaxLength(500); e.Property(r => r.AdminNote).HasMaxLength(500);`
- `TaiNgheVN.Infrastructure/Migrations/20261027084435_AddRmaAndChat.cs:42,45` — cột `Reason TEXT maxLength: 500 not null`, `AdminNote TEXT maxLength: 500 nullable` (SQLite TEXT affinity, không check length).
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:71-75` — chỉ `reason.Trim().Length < 10` → reject; không check `> 500`.
- `TaiNgheVN.Web/Views/Returns/Create.cshtml:74-76` — textarea `minlength="10" required`, không `maxlength`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:84,120` — `AdminNote = adminNote` không cắt/không validate độ dài; Reject chỉ check `IsNullOrWhiteSpace`.
- `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml:167-168,180-181` — input approveNote/rejectNote không `maxlength`.

## Expected vs Actual
- **Expected**: BE validate `reason.Length <= 500`, `adminNote.Length <= 500` (trả lỗi rõ) và FE set `maxlength="500"` khớp schema.
- **Actual**: dữ liệu > 500 ký tự được lưu vào SQLite; schema config 500 không được thực thi.

## Failure scenario & impact
- Khách/script POST `reason` dài 5.000 ký tự → lưu thành công; hiển thị bảng admin/customer bị phá layout; audit/log phình.
- Khi chuyển DB sang SQL Server/Postgres enforce `nvarchar(500)` → insert/update fail (500) hoặc truncate tùy cấu hình.
- **Impact**: thấp trên SQLite hiện tại; là bom hẹn giờ khi đổi provider và làm lệch contract DB.

## Drift dimension
- Cross-layer contract/validation drift (BE/FE vs DB schema).

## Recommended fix
- Thêm validate độ dài ở cả `ReturnsController.Create` (reason) và Admin `Approve`/`Reject` (adminNote), cắt hoặc trả ModelState error; thêm `maxlength="500"` ở textarea/input view.
- Cân nhắc dùng DataAnnotations trên entity hoặc FluentValidation để đồng bộ.

## Verification steps
- POST Create với `reason = new string('a', 501)` → phải bị từ chối với thông báo (hiện tại: lưu thành công).
- POST Admin Reject với `adminNote` 501 ký tự → phải bị từ chối; kiểm tra DB không có bản ghi vượt 500.
- Kiểm tra HTML có `maxlength="500"` trên các field liên quan.

## Links
- Source flow: [[FLOW-RMA-01_return-request-creation]], [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-010_approve-audit-outside-tx]]
- Resolved by: [[ISSUE-DB-016_length-limits-not-enforced]]

> **Resolved by [[ISSUE-DB-016_length-limits-not-enforced]]** — cùng fix `13832e2` (batch wave 19; prior partial `1ac2c23`): canonical cluster DB-016 hoàn tất, `ReturnRequest.ReasonMaxLength/AdminNoteMaxLength=500` SSOT flows qua entity annotation/EF/controller/views; xem `## Fix Verification` trong canonical.
