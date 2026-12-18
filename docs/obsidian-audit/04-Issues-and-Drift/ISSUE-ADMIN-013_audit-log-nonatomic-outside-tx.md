---
id: ISSUE-ADMIN-013
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 28875b2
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

## Fix Verification
- **Status:** fixed (wave 11) · **fix_commit:** `28875b2` (rework; prior fix `fb62b1a`) · **red_commit:** `0e2045a` + follow-up `054df9f` · **baseline:** `6725c96` (branch `fix/audit-atomic`, worktree `fix-audit-atomic`) · **merge HEAD:** `ed42cee`.
- **Root cause:** `AuditLogger.LogAsync`/`LogProductChangeAsync`/`LogStatusChangeAsync` gọi `SaveChangesAsync` riêng sau khi business commit (hoặc flush pending changes ngoài transaction) → audit record có thể mất khi business rollback hoặc thất bại sau commit, và audit insert fail không rollback business; một số action (CancelPO/Reject/Complete/CreatePO) không có transaction bao audit.
- **Fix tóm tắt:** `AuditLogger` chuyển sang staging-only `AddLog`/`AddProductChange`/`AddStatusChange` (serialize old/new, actor/IP/UTC timestamp, add `AuditLog` vào shared DbContext, KHÔNG `SaveChanges`; xóa `LogAsync`/`Log*ChangeAsync`); mọi call site stage audit trước business `SaveChanges`/`Commit` trong cùng transaction: `InventoryController` CreatePO (Serializable tx, SaveChanges lấy real `po.Id` → AddLog EntityId thật → SaveChanges audit → commit), CompletePO/CancelPO/Adjust; Admin `OrdersController` UpdateStatus/ConfirmLegacyOnlinePayment; Admin `ReturnsController` Approve/Reject/Complete; Web `ProductsController` Edit (AddProductChange trước final SaveChanges/commit); audit insert fail rollback toàn bộ business (test trigger).
- **Files changed (6):** `TaiNgheVN.Web/Services/AuditLogger.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-013_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-med-a REJECT seq 544 nêu blocker: `InventoryController.CreatePO` capture `po.Id` TRƯỚC `SaveChanges` → persisted `AuditLog.EntityId = '0'` thay vì real generated `PurchaseOrder.Id` (regression traceability). Rework `28875b2` (red `054df9f`): CreatePO mở Serializable tx, SaveChanges PO lấy real Id, AddLog(po.Id), SaveChanges audit, commit; rollback nếu audit fail; thêm test happy-path `Inventory_CreatePO_Success_PersistsAuditWithGeneratedPurchaseOrderId`; bỏ luôn shim `LogAsync`. Prover recheck PASS seq 548; critic-8 PASS seq 551.
- **Commands + raw result:**
  - Red `0e2045a` (chỉ thêm test file) — red rerun độc lập seq 551 (export `0e2045a`) → **9 failed / 3 passed** (LogAsync flush pending; rollback Adjust/CancelPO/CreatePO/Orders UpdateStatus/ConfirmLegacyOnlinePayment/Returns Reject/Complete/Products Edit fail; 3 pass success-path guards); follow-up red `054df9f` trên `fb62b1a` → **1 failed / 12 passed** (CreatePO EntityId `'0'`).
  - Targeted `AuditFix_ISSUE_ADMIN_013` (worktree) → Total 13, Passed 13, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 749, Failed 0, Skipped 0, Total 749; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 11 (seq 553, HEAD `ed42cee`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 772, Failed: 0, Skipped: 0, Total: 772` (+36 từ wave 10); 19 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS recheck (seq 548; sau reject seq 544 → rework `28875b2`) · critic-8 PASS (seq 551) · integrator-4 wave 11 PASS (seq 553) · coordinator duyệt (seq 554).
- **Alias resolved:** [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]], [[ISSUE-RMA-010_approve-audit-outside-tx]] (cùng fix `28875b2`).
- **Residual (non-blocking):** `AddLog` là staging-only — caller tương lai quên `SaveChanges`/commit sẽ mất audit im lặng (không compile/runtime guard; đã bỏ shim `LogAsync`); non-relational provider fallback (`IsRelational false`) không atomic được business+audit (CreatePO save PO rồi audit; CancelPO/Reject/Complete/Adjust mut+audit một SaveChanges không explicit tx; project/prod/tests SQLite relational); CancelPO và Returns Reject không có try/catch quanh SaveChanges/commit (audit fail throw 500 sau rollback, không orphan; UX khác CompletePO/Adjust có TempData error); CreatePO cũng 500 khi audit fail (rollback qua await-using dispose, không friendly message); `AddLog` serialize old/new sync (object graph không hỗ trợ sẽ throw trước staging — call site hiện đều anonymous object/string); `OrdersController` chỉ catch `DbUpdateException` (exception khác dựa tx dispose rollback + propagate 500); shim `LogAsync` đã xóa (out-of-repo caller sẽ break, trong repo không còn).
