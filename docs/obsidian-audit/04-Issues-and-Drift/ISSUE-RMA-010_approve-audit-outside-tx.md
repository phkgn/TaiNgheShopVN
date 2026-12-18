---
id: ISSUE-RMA-010
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 28875b2
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Services/AuditLogger.cs
tags:
  - audit/rma
  - issue
  - transaction
  - observability
---

# ISSUE-RMA-010 — Approve ghi audit sau khi commit nhưng trong try; catch rollback transaction đã commit và không log exception

## Summary
Trong `Approve`, `tx.CommitAsync()` chạy trước `_audit.LogAsync(...)` nhưng cả hai nằm trong cùng `try`. `AuditLogger.LogAsync` gọi `SaveChangesAsync` nên có thể throw; khi đó catch gọi `tx.RollbackAsync()` trên transaction đã commit (throw `InvalidOperationException`) và chỉ set TempData generic, không log exception. Kết quả: dữ liệu approve/refund/restock đã commit nhưng không có audit, user thấy lỗi 500, retry bị redirect im lặng.

## Severity rationale
- **Low**: chỉ xảy ra khi audit write lỗi (ví dụ DB busy/lỗi tạm thời); hệ quả chính là mất audit trail + thông báo lỗi sai lệch; không làm sai refund/stock vì đã commit.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:69-109` — `try { ... SaveChangesAsync; await tx.CommitAsync(); await _audit.LogAsync(...); TempData["Success"]... } catch { await tx.RollbackAsync(); TempData["Error"] = "Lỗi khi duyệt. Thử lại."; }`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:100-102` — thứ tự `CommitAsync` rồi `_audit.LogAsync` nằm trong try.
- `TaiNgheVN.Web/Services/AuditLogger.cs:18-35` — `LogAsync` thêm `AuditLog` vào cùng `_db` và gọi `await _db.SaveChangesAsync();` → có thể throw.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:105-109` — catch không nhận biến exception, không `_logger.LogError`; gọi `RollbackAsync()` bất kể transaction đã commit.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:64` — lần retry gặp `r.Status != Pending` → `RedirectToAction(nameof(Index))` im lặng (không thông báo đã duyệt trước đó).

## Expected vs Actual
- **Expected**: audit nằm trong cùng transaction (atomic với approve) hoặc nếu ngoài thì được bọc riêng để lỗi audit không kích hoạt rollback giả; exception phải được log; retry hiển thị trạng thái đã xử lý.
- **Actual**: lỗi audit → catch gọi Rollback trên tx đã commit → exception thứ cấp; user thấy lỗi; audit mất; exception gốc không được log.

## Failure scenario & impact
- Admin bấm Approve; transaction commit thành công (refund + kho + điểm đã lưu). `AuditLogger.LogAsync` throw (ví dụ lock/timeout).
- Catch gọi `tx.RollbackAsync()` → `InvalidOperationException` (transaction completed) → HTTP 500.
- Admin tưởng lỗi, bấm lại → `r.Status == Approved` → redirect Index không thông báo; audit log không có bản ghi Approve.
- **Impact**: mất audit trail cho giao dịch tài chính; trải nghiệm lỗi gây hiểu nhầm; khó điều tra sự cố vì exception bị nuốt.

## Drift dimension
- Edge cases/data integrity (transaction boundary, lỗi một phần); observability.

## Recommended fix
- Chuyển `_audit.LogAsync` vào trong transaction trước `CommitAsync` (AuditLogger dùng cùng `_db` nên SaveChanges sẽ nằm trong tx), hoặc tách try/catch riêng cho audit sau commit và không rollback tx đã commit.
- Trong catch: chỉ rollback nếu transaction chưa commit; log exception (`_logger.LogError(ex, ...)`); thông báo lỗi chính xác.
- Khi `r.Status != Pending` ở Approve/Reject/Complete, set TempData thông báo trạng thái hiện tại thay vì redirect im lặng.

## Verification steps
- Giả lập `AuditLogger` throw trong test/integration → Approve phải rollback toàn bộ (nếu audit trong tx) hoặc vẫn thành công kèm cảnh báo/log lỗi audit (nếu audit tách riêng); không được 500 do rollback tx đã commit.
- Kiểm tra log có ghi exception khi lỗi.
- Bấm Approve lần 2 trên request đã Approved → có thông báo "đã xử lý", không im lặng.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]]
- Resolved by: [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]]

> **Resolved by [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]]** — cùng fix `28875b2` (wave 11): `AuditLogger` staging-only `AddLog` trước `SaveChanges`/commit trong transaction của Returns Approve/Reject/Complete (approve audit giờ nằm trong cùng transaction với refund/restock/points); xem `## Fix Verification` trong canonical.
