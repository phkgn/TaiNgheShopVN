---
id: ISSUE-STOCK-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: c13ca35
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Services/StockService.cs
tags:
  - audit/stock
  - issue
  - race-condition
  - data-integrity
---

# ISSUE-STOCK-003 — `CompletePO` kiểm tra `Status == Draft` ngoài transaction, không cập nhật trạng thái có điều kiện → có thể nhập kho 2 lần

> **Resolved by [[ISSUE-DB-006_po-complete-race-silent-skip]]** (fix commit `c13ca35`, wave 3; xem "Fix Verification" ở canonical issue). Alias file giữ lại để tra cứu dedupe.

## Summary
`InventoryController.CompletePO` đọc PO, check `po.Status != Draft` rồi mới mở transaction; bên trong transaction không có `ExecuteUpdate ... WHERE Status == Draft` hay update có điều kiện nào trước khi cộng kho. Hai request CompletePO đồng thời cùng đọc `Draft` đều có thể cộng kho và cùng ghi `Completed` (trên DB không serialize ghi) → nhập kho gấp đôi. `CancelPO` cũng check trạng thái trước khi save không có guard đồng thời. [Verified code; khả năng double trên SQLite bị hạn chế bởi write lock [Unverified/Assumed]]

## Severity rationale
Medium: cần 2 admin thao tác đồng thời (hoặc double-submit/retry mạng) nên xác suất thấp; hậu quả là tồn kho tăng ảo gấp đôi + StockLog trùng, sai lệch dữ liệu kho/cost. Trên SQLite có thể ném "database is locked" → rollback (fail an toàn); trên SQL Server/Postgres/DB không khóa ghi tuần tự sẽ double thành công. [Unverified/Assumed cho DB ngoài SQLite]

## Evidence
- `Areas/Admin/Controllers/InventoryController.cs:95-114`:
  - L97-98: load PO + Items.
  - L99: `if (po.Status != PurchaseOrderStatus.Draft) ... return`.
  - L100: `await using var tx = await _db.Database.BeginTransactionAsync();`
  - L103: `await _stock.ImportFromPOAsync(po, ...)` (cộng stock + Add StockLog).
  - L104-106: `po.Status = Completed; po.CompletedAt = UtcNow; SaveChanges`.
  - Không có `UPDATE PurchaseOrders SET Status='Completed' WHERE Id=@id AND Status='Draft'` kiểm tra `affected == 1`.
- So sánh pattern đã làm đúng ở chỗ khác: `Admin/Controllers/OrdersController.cs:118-126` và `AccountController.cs:477-488` dùng `ExecuteUpdateAsync` có điều kiện trạng thái và kiểm tra `updated == 0` để chặn race 2 lần hoàn kho. [Verified]
- `CancelPO` (`InventoryController.cs:118-128`) cũng check `po.Status != Draft` sau `FindAsync`, save không điều kiện; có thể đè lên `Completed` nếu chạy đồng thời với CompletePO (last-write-wins) → PO đã nhập kho nhưng status bị đổi Cancelled. [Verified code path]

## Expected vs Actual
- **Expected**: Chuyển `Draft → Completed` là thao tác atomic, chỉ đúng 1 request thắng; request thua nhận thông báo "Phiếu đã xử lý rồi" và không cộng kho.
- **Actual**: Mọi request đều qua check ngoài transaction; không có guard DB/transaction nào đảm bảo chỉ 1 request cộng kho.

## Failure scenario & impact
1. Admin A và B cùng bấm "Nhập kho" phiếu #5 (hoặc A double-click): cả hai load `Draft`, cả hai `ImportFromPOAsync` (+60), cùng SaveChanges.
2. Trên DB cho phép 2 transaction: tồn kho +120, 2 bộ StockLog Import, PO chỉ có `TotalQty=60` → đối soát lệch 60, bán vượt tồn thực.
3. `AuditLog` ghi 2 lần Import (sau commit) càng làm khó truy vết.
4. Xảy ra CompletePO + CancelPO đồng thời → hàng đã cộng nhưng PO hiển thị "Đã hủy". [Verified logic]

## Drift dimension
Edge cases/data integrity (transaction boundary, race, TOCTOU) + architecture (guard phải nằm trong DB/transaction).

## Recommended fix
- Trong transaction, trước khi import: thực hiện conditional update:
  `var updated = await _db.PurchaseOrders.Where(p => p.Id == id && p.Status == PurchaseOrderStatus.Draft).ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PurchaseOrderStatus.Completed).SetProperty(p => p.CompletedAt, now));`
  Nếu `updated == 0` → rollback + "Phiếu đã xử lý rồi."; sau đó mới `ImportFromPOAsync` + save log. Lưu ý set `po.Status` tracked không ghi đè (đánh dấu IsModified=false) giống pattern OrdersController.
- Tương tự cho `CancelPO`: conditional update `WHERE Status == Draft` và kiểm `updated == 0`.
- Ghi AuditLog bên trong/ngay sau commit, không ảnh hưởng tính nguyên tử.
- (Đề xuất chung) áp dụng cùng pattern conditional update cho `Admin/ReturnsController.Approve` vì cùng TOCTOU restock/refund.

## Verification steps
1. Viết integration test SQLite 2 context song song gọi CompletePO cùng id → đúng 1 thành công, tồn kho +1 lần, chỉ 1 bộ StockLog Import, 1 Order... PO Completed.
2. Gọi CompletePO lần 2 → nhận "Phiếu đã xử lý rồi", không đổi stock.
3. Giả lập CancelPO sau Complete → không đổi status Completed.

## Links
- [[BR-STOCK-03_purchase-order-import]]
- [[BR-STOCK-02_restock-on-cancel-and-return]]
- [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]]
- Resolved by: [[ISSUE-DB-006_po-complete-race-silent-skip]] (fix `c13ca35`, prover-stock seq 167 · critic-1 seq 169 · integrator wave 3 seq 176)
