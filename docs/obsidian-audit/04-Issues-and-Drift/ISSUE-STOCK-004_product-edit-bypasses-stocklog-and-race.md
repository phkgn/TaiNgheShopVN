---
id: ISSUE-STOCK-004
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 6abc832
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/stock
  - issue
  - data-integrity
  - race-condition
  - audit-trail
---

# ISSUE-STOCK-004 — Sửa sản phẩm (Products/Edit) ghi đè tồn kho trực tiếp, bỏ qua StockLog và không chống lost-update với checkout

## Summary
`ProductsController.Edit` (POST) cập nhật `Product.Stock` và từng `ProductVariant.Stock` bằng giá trị form tuyệt đối trực tiếp qua EF, **không** gọi `StockService`, **không** tạo `StockLog` (chỉ có `AuditLog` tóm tắt product). Variant không có concurrency token và `Product.ConcurrencyStamp` không đổi khi checkout trừ kho, nên thao tác Edit đồng thời với đặt hàng có thể ghi đè tồn vừa bán (resurrect hàng ảo). [Verified]

## Severity rationale
High: thay đổi tồn kho không có vết `StockLog` (mất khả năng đối soát/biến động kho) + lost-update làm tồn sai lệch về sau, xảy ra qua màn hình admin/manager hợp lệ. [Verified]

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:338-445`:
  - L338: load `existing` (Include Variants) — không transaction, không khóa.
  - L349: `existing.Stock = product.Stock;` (bị L442-445 ghi đè nếu có variant).
  - L410-423: `ev.Stock = pv.Stock` (ghi đè tuyệt đối từ form); L424-437: thêm variant mới với `Stock = pv.Stock`.
  - L442-445: `if (postedVariants.Count > 0) existing.Stock = postedVariants.Sum(v => v.Stock);`
  - L450: `await _repo.SaveChangesAsync();` — không gọi `StockService.AdjustAsync`/`DeductForSaleAsync`, không `AddLog(StockChangeType.Adjust)`.
  - L453: chỉ `_audit.LogProductChangeAsync` với snapshot `{Price, SalePrice, Stock, Name}` (chỉ product-level, không chi tiết variant diff).
- `Views/Products/Edit.cshtml:224-229` cho phép sửa `Variants[i].Stock` trực tiếp; `:58-64` ô `Stock` readonly cho variant product.
- Không có guard lost-update:
  - `ProductVariant` không có `ConcurrencyStamp`/rowversion (`AppDbContext.cs:210-222`).
  - Checkout cập nhật variant bằng `ExecuteUpdateAsync` (`StockService.cs:66-68`) không qua entity token; product stock sync `product.Stock = Sum(...)` (`StockService.cs:84`, save ở `CheckoutController.cs:326`) nhưng **không đổi `Product.ConcurrencyStamp`** — nên khi Edit save với `WHERE ConcurrencyStamp = original` (L341, L353) vẫn khớp và ghi đè `Stock` product + variant về giá trị form cũ.
- So sánh: mọi mutation tồn kho khác đều ghi StockLog (`StockService.cs:36-45,82,104,145,179,203,233`). Điều chỉnh thủ công yêu cầu `Admin` (`InventoryController.cs:132`), còn Edit cho `Admin,Manager` (`ProductsController.cs:271`) → bypass cả phân quyền lẫn audit. [Verified]

## Expected vs Actual
- **Expected**: Mọi thay đổi tồn kho (kể cả qua form sửa sản phẩm) đi qua `StockService`/ghi `StockLog` (Adjust) với kiểm soát đồng thời; hoặc khóa stock trên form Edit (readonly + chỉ chỉnh qua Inventory/Adjust).
- **Actual**: Edit ghi đè stock variant trực tiếp, không log kho, không token; đua với checkout cho phép bán lại hàng đã bán hoặc mất hàng vừa nhập. [Verified]

## Failure scenario & impact
1. Variant A còn 10. Admin mở Edit (thấy 10). Khách mua 3 → DB variant A = 7; checkout sync `Product.Stock`. Admin bấm Lưu (form vẫn gửi `Stock=10`) → `ev.Stock = 10` ghi đè → tồn thành 10 (dư 3, có thể oversell 3 chiếc).
2. Ngược lại: Admin tăng variant stock bằng Edit từ 10→20; không có StockLog Adjust; báo cáo biến động kho không có dòng nào; `Product.Stock` được sync nhưng không có reference/performedBy.
3. Manager (không phải Admin) đổi tồn kho qua Edit được dù màn hình Inventory Adjust chặn Manager. [Verified]
4. Xóa hết variant trong Edit: ô readonly `Stock` bị JS tính về 0 (`Edit.cshtml:341-352`) → `existing.Stock = 0` (L349) khi `postedVariants.Count == 0` → tồn product về 0, không log. [Verified]

## Drift dimension
Data integrity (lost update, race) + authorization/audit bypass (Manager/Admin, not via StockService) + SSOT (nhiều write path tồn kho).

## Recommended fix
- Tách đường sửa stock khỏi Edit sản phẩm: form Edit chỉ sửa metadata/giá/variant price/SKU; stock thay đổi qua `Inventory/Adjust` (Admin) hoặc thêm action riêng có gọi `StockService.AdjustAsync` + kiểm tra chênh lệch để ghi StockLog.
- Nếu vẫn cho sửa stock trong Edit: (a) bọc transaction, reload stock từ DB trước khi tính delta, dùng `StockService.AdjustAsync`/ghi StockLog cho từng diff variant/product; (b) thêm `ConcurrencyStamp` cho `ProductVariant` hoặc conditional `ExecuteUpdate`; (c) yêu cầu role `Admin` cho phần đổi stock; (d) khi xóa hết variant, giữ `Product.Stock` hiện tại thay vì đọc ô readonly 0.
- Thống nhất rule phân quyền: nếu Manager được sửa stock thì bỏ hạn chế Admin ở Adjust (hoặc ngược lại), tránh 2 cửa khác quyền nhau.

## Verification steps
1. Tạo test/race thủ công: load Edit variant stock=10 → giả lập checkout trừ 3 (DB=7) → POST Edit với `Stock=10` → kết quả phải không ghi đè (báo lỗi đồng thời) hoặc cộng/trừ theo delta đúng; hiện tại sẽ thành 10.
2. Sửa stock variant qua Edit → kiểm tra `StockLogs` có bản ghi Adjust tương ứng với diff (hiện tại rỗng).
3. Xóa toàn bộ variant của product còn 15 → `Product.Stock` không được nhảy về 0 ngoài ý muốn.
4. Login Manager, POST Edit đổi stock → bị chặn (nếu chọn rule Admin-only).

## Links
- [[BR-STOCK-04_manual-stock-adjustment]]
- [[BR-STOCK-01_stock-deduction-and-availability]]
- [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]]
- [[ISSUE-STOCK-011_adjust-silent-noop-false-success]]
- Alias resolved: [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]]

## Fix Verification
- **Status:** fixed (wave 4) · **fix_commit:** `6abc832` · **red_commit:** `b155c5a` · **baseline:** `442db90` (branch `fix/stock-edit`).
- **Files changed:** `TaiNgheVN.Web/Controllers/ProductsController.cs` (Edit đi qua `StockService.AdjustAsync` + StockLog, kiểm tra role Admin cho phần đổi stock, chặn xóa variant còn tồn, giữ `Product.Stock` khi xóa hết variant zero-stock, transaction + `ConcurrencyStamp` OriginalValue, `DbUpdateConcurrencyException` → rollback + báo lỗi), `TaiNgheVN.Web/Services/StockService.cs` (bump `Product.ConcurrencyStamp` trên mọi write path: DeductForSale, ReturnOnCancel, ImportFromPO, ReturnItems, Adjust), `TaiNgheVN.Web/Views/Products/Edit.cshtml` (readonly stock cho non-Admin + hidden `ConcurrencyStamp`), `TaiNgheVN.Tests/AuditFix_ISSUE-STOCK-004_Tests.cs` (mới, 12 case).
- **Commands + raw result:**
  - Targeted `AuditFix_ISSUE_STOCK_004` → Total 12, Passed 12, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Failed 0, Passed 381, Skipped 0, Total 381.
  - Integrator wave 4 (seq 201, HEAD `0304a7b`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 391, Failed: 0, Skipped: 0, Total: 391`; same 12 migrations coherent, pending model diff chỉ còn 18 seed UpdateData ops có sẵn.
- **Gate confirmations:** prover-stock2 PASS (seq 196) · critic-4 PASS (seq 199) · integrator-2 wave 4 PASS (seq 201).
- **Alias resolved:** [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]] (toàn bộ write path của `StockService` nay bump `ConcurrencyStamp`, được fix/prover/critic xác nhận).
- **Residual (non-blocking):** file upload/delete và `AuditLog` vẫn ngoài DB transaction (pre-existing); race test mô phỏng stale-form tuần tự (guard thực tế là EF `WHERE ConcurrencyStamp` + SQLite lock); `ProductsController.Create` vẫn cho Manager set tồn kho ban đầu không có StockLog (sibling ngoài scope); nhánh non-relational (InMemory) không có transaction thật (production dùng SQLite).
