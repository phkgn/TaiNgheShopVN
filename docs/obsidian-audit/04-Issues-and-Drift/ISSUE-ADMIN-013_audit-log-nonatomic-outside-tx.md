---
id: ISSUE-ADMIN-013
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/admin
  - audit/issue
  - drift/data-integrity
  - dimension/architecture
---

# ISSUE-ADMIN-013 — `AuditLogger.LogAsync` dùng shared `AppDbContext` + `SaveChangesAsync` ngoài transaction nghiệp vụ

## Summary
`AuditLogger` là scoped service dùng chung instance `AppDbContext` với controller; `LogAsync` thêm `AuditLog` rồi gọi `await _db.SaveChangesAsync()` (không try/catch, không transaction riêng). Các call-site admin đều **commit nghiệp vụ trước rồi mới gọi audit** (`OrdersController.UpdateStatus`, `ReturnsController`, `InventoryController`, `ProductsController`). Hệ quả: (a) lỗi khi ghi audit sau commit làm request trả 500 trong khi nghiệp vụ đã lưu và không có log; (b) vì cùng DbContext, `SaveChangesAsync` trong AuditLogger có thể flush mọi entity đang dirty ngoài ý muốn nếu call-site quên save trước; (c) audit không nằm trong transaction/không atomic với thay đổi.

## Severity rationale
**Medium** — mất vết kiểm toán/khó truy vết và lỗi 500 gây hiểu nhầm "thao tác thất bại" dù dữ liệu đã đổi; chưa gây mất dữ liệu nghiệp vụ nhưng phá tính tin cậy của audit log. (Order/Return đã được các worker khác ghi nhận ở `ISSUE-ORDER-010`/`ISSUE-RMA-010`; issue này bao quát hợp đồng service dùng chung + các call-site Inventory/Products chưa được ghi.)

## Evidence
- `TaiNgheVN.Web/Services/AuditLogger.cs:18-35` — `LogAsync` thêm `AuditLog` vào `_db.AuditLogs` (`:22-33`), gọi `await _db.SaveChangesAsync()` (`:34`), không catch/transaction [Verified].
- `TaiNgheVN.Web/Program.cs:229-231` — `AuditLogger` và `AppDbContext` đều scoped; `AuditLogger` nhận `AppDbContext` qua constructor (`AuditLogger.cs:11-15`) → dùng chung change tracker với controller [Verified].
- `InventoryController.cs:84-87` — `PurchaseOrders.Add(po); SaveChangesAsync(); await _audit.LogAsync(...)`; `:106-109` — `SaveChangesAsync` → `tx.CommitAsync()` → `LogAsync`; `:124-125` — SaveChanges → Log; `:137-139` — `_stock.AdjustAsync(...); SaveChangesAsync(); LogAsync(...)` [Verified].
- `OrdersController.cs:178-180` — SaveChanges → Commit → `LogStatusChangeAsync` [Verified].
- `ReturnsController.cs:99-102` — SaveChanges → Commit → `LogAsync`; `:137-138` — SaveChanges → `LogStatusChangeAsync` [Verified].
- `ProductsController.cs:450-453` — `SaveChangesAsync()` trong try → `_audit.LogProductChangeAsync(...)`; catch chỉ bắt `DbUpdateConcurrencyException` (L457), exception từ audit không được bắt → 500 sau khi sản phẩm đã lưu [Verified].
- `AuditLog` entity `Core/Entities/AuditLog.cs` — không FK; schema log có index.

## Expected vs Actual
- **Expected:** audit log là một phần của transaction nghiệp vụ (cùng commit/rollback) hoặc ghi bù an toàn ngoài transaction có try/catch + báo cảnh báo; `AuditLogger` không âm thầm commit pending changes của caller; lỗi audit không biến thao tác đã thành công thành 500 không rõ ràng.
- **Actual:** mọi call-site gọi audit sau khi commit; `LogAsync` tự `SaveChangesAsync`. Nếu DB lock/đĩa đầy/lỗi serialize tại `SaveChangesAsync` của audit: nghiệp vụ đã commit nhưng request lỗi 500, `AuditLogs` thiếu row; `ProductsController` không catch. `AuditLogger` là service dùng chung nên bất kỳ caller nào gọi trước khi save sẽ commit luôn entity khác.

## Failure scenario & impact
1. Admin cập nhật tồn kho (`InventoryController.Adjust`): `SaveChanges` lưu StockLog/Product stock thành công; `_audit.LogAsync` gặp SQLite `database is locked` (request khác giữ khóa) → exception bubble → HTTP 500.
2. Admin thấy lỗi tưởng chưa lưu, bấm lại → tồn kho bị adjust lần nữa; bảng `AuditLogs` không có bản ghi cho lần đầu (và có thể thiếu cả lần sau nếu lỗi).
3. Sửa giá sản phẩm (`ProductsController`) tương tự: giá đã đổi nhưng báo lỗi; không có AuditLog — đúng lúc cần truy vết nhất.

## Drift dimension
Data integrity/transactions + architecture (shared scoped DbContext giữa service và caller; implicit SaveChanges) + auditability.

## Recommended fix
- Đổi hợp đồng `AuditLogger`: thêm `AddLog(...)` chỉ thêm entity vào context (không SaveChanges) để call-site gọi **bên trong** transaction trước `SaveChanges/Commit`; hoặc tạo `AuditLogger.LogAsync` dùng DbContext/transaction riêng (không shared) để tách hẳn.
- Với audit ngoài transaction: bọc try/catch, log lỗi (ILogger) và không trả 500 nếu nghiệp vụ đã commit; hoặc dùng outbox.
- Rà soát call-site Inventory (CompletePO/Adjust/CancelPO/CreatePO), Products, Orders, Returns: đưa audit vào cùng transaction hoặc gọi `AddLog` trước SaveChanges.
- Test: inject `AuditLogger` stub throw → action phải rollback (nếu cùng tx) hoặc vẫn thành công + ghi log lỗi (nếu tách); không tạo bản ghi nghiệp vụ mồ côi.

## Verification steps
1. Viết test service với DbContext SQLite in-memory: thêm entity chưa SaveChanges, gọi `AuditLogger.LogAsync` → kiểm tra entity không bị flush ngoài ý muốn (hoặc sau khi sửa thành `AddLog`, test transaction rollback của cả hai).
2. Giả lập `SaveChanges` của audit throw sau khi nghiệp vụ commit → response không 500 (hoặc nếu đưa vào tx thì toàn bộ rollback, dữ liệu không đổi).
3. Kiểm tra `AuditLogs` có bản ghi sau mỗi thao tác Adjust/Product update thành công.

## Links
- Source rule: [[BR-ADMIN-07_audit-log-contract]]
- Related: [[ISSUE-ADMIN-014_audit-coverage-gaps]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
