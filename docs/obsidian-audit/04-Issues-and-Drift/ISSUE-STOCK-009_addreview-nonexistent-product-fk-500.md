---
id: ISSUE-STOCK-009
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 46b51e1
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/stock
  - issue
  - error-handling
  - validation-drift
---

# ISSUE-STOCK-009 — `AddReview` không kiểm tra `productId` tồn tại → FK violation/HTTP 500 với request tự chế

## Summary
`AddReview(productId, rating, comment)` không truy vấn `Products` trước khi tạo `Review`. `Reviews.ProductId` là FK bắt buộc (`OnDelete Cascade`), SQLite của EF Core bật `foreign_keys` mặc định. POST với `productId` không tồn tại (hoặc đã bị xóa giữa chừng) sau khi qua check "đã mua" (cần đơn có OrderItem product đó — thường khó với productId rác, nhưng nếu product bị xóa sau khi có đơn thì `HasOrdersAsync` chặn xóa; với dữ liệu bất nhất/kịch bản khác vẫn có thể) → `DbUpdateException` không được bắt → 500. [Verified code path; FK enforcement SQLite [Verified behavior của EF SQLite mặc định]]

## Severity rationale
Low: khó đạt điều kiện vì check `purchased` phải có OrderItem với `productId`; tuy nhiên controller không có bất kỳ kiểm tra product tồn tại nào và `Details` cũng trả NotFound cho product không tồn tại — thiếu guard phòng thủ, lỗi sẽ là 500 thay vì 404/redirect. [Verified]

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:134-148`: chỉ check `existing` và `purchased` (query `Orders...OrderItems.Any(oi => oi.ProductId == productId)`), không `_db.Products.AnyAsync(p => p.Id == productId)`.
- `:155-166`: tạo `Review { ProductId = productId, ... }` + `SaveChangesAsync` không try/catch.
- `AppDbContext.cs:176-179`: `Review.Product` FK `ProductId`, `OnDelete(DeleteBehavior.Cascade)`, required (ProductId int non-nullable).
- Đối chiếu: `Details` trả `NotFound()` khi product không tồn tại (`ProductsController.cs:89`), nên contract "product không tồn tại → 404" không được AddReview theo.
- Không có test cho AddReview.

## Expected vs Actual
- **Expected**: request với `productId` không tồn tại bị từ chối sớm (404/redirect + thông báo), không có lỗi 500.
- **Actual**: với dữ liệu không nhất quán (OrderItem trỏ product đã bị xóa do cascade/bulk/SQL thủ công) request đi tới `SaveChangesAsync` → FK constraint failed → `DbUpdateException` → HTTP 500.

## Failure scenario & impact
- Dữ liệu OrderItem mồ côi (product bị xóa ngoài luồng, seed lỗi, hoặc import DB) cho phép user đã "mua" product không còn tồn tại; user submit review từ trang cache cũ sau khi admin xóa product (cascade xóa OrderItems? OrderItem FK Restrict nên xóa product bị chặn nếu còn OrderItem — nhưng admin xóa product qua `HasOrdersAsync` cũng chặn; đường còn lại là DB inconsistency). Kết quả là 500 và log lỗi; không gây dữ liệu sai.
- Đây là lỗ hổng guard phòng thủ/contract nhất quán hơn là khai thác thực tế.

## Drift dimension
Cross-layer contract/validation drift (Details 404 vs AddReview 500) + edge/error handling.

## Recommended fix
- Thêm `if (!await _db.Products.AnyAsync(p => p.Id == productId)) return NotFound();` (hoặc redirect về Products/Index) ở đầu `AddReview`, trước mọi query khác.
- Gộp xử lý `DbUpdateException` (xem ISSUE-STOCK-008).

## Verification steps
1. POST `/Products/AddReview` với `productId=999999` (user không có đơn) → nhận "Chỉ khách hàng đã mua..." hoặc 404, không 500.
2. Seed một OrderItem mồ côi trỏ product không tồn tại (test DB in-memory) rồi gọi AddReview → trả 404/redirect, không `DbUpdateException`.
3. Kiểm tra route Details cùng productId vẫn trả 404.

## Links
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[ISSUE-STOCK-007_addreview-comment-length-unbounded]]
- [[ISSUE-STOCK-008_addreview-duplicate-race-500]]

## Fix Verification
- **Status:** fixed (batch wave 21) · **fix_commit:** `46b51e1` · **red_commit:** `9fdde6a` · **baseline:** `6a1cd6d` (branch `fix/review-product`) · **integrator HEAD:** `740141f`.
- **Root cause:** `ProductsController.AddReview` nhận `productId` bất kỳ rồi insert `Review` không kiểm tra product tồn tại → FK `Review.ProductId` ném `DbUpdateException` 500 (hoặc ghi orphan) thay vì 404.
- **Fix tóm tắt:** `AddReview` thêm guard đầu tiên sau check userId: `_db.Products.AsNoTracking().AnyAsync(p => p.Id == productId)` → `NotFound()` (404) trước DB-016 comment length validation, duplicate precheck, purchase check, rating check, Review write — cùng contract 404 như `Details`; id rác (0, -1, `int.Min`/`int.Max`, 999999) và `OrderItem` trỏ product không tồn tại đều trả NotFound, không set TempData, không tracked Review, không ghi row, không FK exception; fixture STOCK-008 adapt để vẫn trigger FK exception đúng (product tồn tại + ghost `Orders.UserId` → `Reviews.UserId` FK violation, assertion giữ nguyên).
- **Files changed (3):** `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_STOCK-009_Tests.cs` (mới), `TaiNgheVN.Tests/AuditFix_ISSUE_STOCK-008_Tests.cs` (fixture FK precision only, assertions unchanged).
- **Commands + raw result:**
  - Red `9fdde6a` (chỉ thêm test file) — red proof bởi code inspection: baseline FK 500/orphan; HEAD → 8/8 pass.
  - Targeted `AuditFix_ISSUE_STOCK_009` (worktree, real file SQLite `MigrateAsync`) → Total 8, Passed 8, Failed 0, Skipped 0; combined STOCK-009+STOCK-008 → 14/14 pass; related 415/415 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1288, Failed 0, Skipped 0, Total 1288; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 21 (seq 896, HEAD `740141f`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1298, Failed: 0, Skipped: 0, Total: 1298` (+24); 24 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 13 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 881) · critic-8 PASS (seq 884) · integrator-4 batch wave 21 PASS (seq 896) · coordinator duyệt (seq 897).
- **Residual (non-blocking):** guard thêm 1 query `AnyAsync` mỗi AddReview (bounded); race product bị xóa giữa guard và SaveChanges vẫn có thể FK exception (hiếm, chưa catch FK ở đây — ngoài scope; product delete đã guard refs); fixture STOCK-008 adapt (FK ghost Orders.UserId) không weaken; `NotFound()` không có message user-facing (contract giống Details); view/JS không đổi; test real `MigrateAsync`.
