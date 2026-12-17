---
id: ISSUE-STOCK-009
type: issue
severity: Low
status: audited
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
