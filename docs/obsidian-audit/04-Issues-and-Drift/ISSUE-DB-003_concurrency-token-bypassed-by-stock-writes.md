---
id: ISSUE-DB-003
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: 6abc832
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
tags:
  - audit/db
  - db/concurrency
  - db/stock
---

# ISSUE-DB-003 — Concurrency token của Product bị bypass bởi các write tồn kho

> **Resolved by [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]]** (fix commit `6abc832`, wave 4; xem "Fix Verification" ở canonical issue). Alias file giữ lại để tra cứu dedupe.

## Summary
`Product.ConcurrencyStamp` được cấu hình `IsConcurrencyToken` và chỉ được đổi trong `ProductsController.Edit`. `StockService` (bán, hủy đơn, nhập PO, hoàn RMA, adjust) sửa `Stock` bằng `ExecuteUpdate` hoặc tracked update nhưng không cập nhật token → admin Edit đọc stamp cũ vẫn UPDATE thành công, ghi đè tồn kho.

## Severity rationale
High: lost update trên tồn kho có thể hồi sinh hàng đã bán (oversell) hoặc xóa điều chỉnh kho vừa thực hiện; optimistic concurrency được thiết kế nhưng không có hiệu lực với các write path chính.

## Evidence
- `AppDbContext.cs:63-65` `ConcurrencyStamp` `IsConcurrencyToken().HasMaxLength(36)` — [Verified].
- `ProductsController.cs:341` set `OriginalValue` từ hidden field; `:353` gán stamp mới; catch `DbUpdateConcurrencyException` `:457-461` — [Verified].
- `StockService.cs:68, 91` dùng `ExecuteUpdateAsync` giảm `Stock` không đụng stamp; các nhánh tracked (`:84, 118, 147, 181, 205, 239`) chỉ set `Product.Stock`/`Variant.Stock` — [Verified].
- `Product` navigation/entity không có interceptor/override `SaveChanges` nào tự bump stamp — [Verified].
- Form Edit post stamp qua `<input type="hidden" asp-for="ConcurrencyStamp" />` (`Views/Products/Edit.cshtml:24`) — [Verified].

## Expected vs Actual
- Expected: bất kỳ thay đổi `Product.Stock` (kể cả qua variant) làm stamp đổi hoặc condition UPDATE dựa trên stock hiện tại, để Edit xung đột sẽ fail.
- Actual: stamp giữ nguyên sau bán/hủy/PO/adjust; Edit dùng stamp cũ ghi đè `Stock` mà không nhận `DbUpdateConcurrencyException`.

## Failure scenario & impact
1) Admin mở Edit Product X: giá/stock cũ (stamp S). 2) Khách mua 1 chiếc (variant hoặc non-variant) — DB stock giảm 1, stamp vẫn S. 3) Admin sửa giá rồi Lưu: `UPDATE Products SET ..., Stock=@oldStock, ConcurrencyStamp=@new WHERE Id=X AND ConcurrencyStamp='S'` thành công (vì stamp còn S). Kết quả: tồn kho hồi lại +1 so với thực tế; có thể bán vượt; `StockLog` vẫn ghi Sale nhưng `Product.Stock` không khớp, lại làm lệch dual stock ([[ISSUE-DB-002_stock-dual-source-of-truth-drift]]).

## Drift dimension
Edge cases/data integrity (concurrency, transactions/race).

## Recommended fix
- Mọi write vào Product/ProductVariant phải bump `Product.ConcurrencyStamp = Guid.NewGuid().ToString()` trong cùng transaction (kể cả `ExecuteUpdateAsync`: `.SetProperty(p => p.ConcurrencyStamp, ...)`), hoặc dùng `ExecuteUpdate` có điều kiện phiên bản riêng.
- Hoặc bỏ `Product.ConcurrencyStamp` làm rowversion cho stock, chuyển sang rowversion/version tăng dần do DB quản lý; thêm interceptor `SaveChanges` cập nhật stamp cho entity bị sửa.

## Verification steps
1. Test tích hợp SQLite in-memory: đọc Product stamp S, chạy `DeductForSaleAsync`/`ReturnOnCancelAsync`/`AdjustAsync`, reload → stamp phải khác S.
2. Mô phỏng 2 context: context A load Product stamp S; context B bán 1; A Edit gán Stock cũ + stamp S rồi Save → phải ném `DbUpdateConcurrencyException`.
3. Kiểm tra `StockLog` và `Products.Stock` khớp sau 2 thao tác đồng thời.

## Links
- Source rule: [[BR-DB-02_stock-integrity-and-concurrency]]
- Liên quan: [[ISSUE-DB-001_nondeterministic-seed-migration-churn]], [[ISSUE-DB-002_stock-dual-source-of-truth-drift]]
- Resolved by: [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] (fix `6abc832`, prover-stock2 seq 196 · critic-4 seq 199 · integrator wave 4 seq 201)
