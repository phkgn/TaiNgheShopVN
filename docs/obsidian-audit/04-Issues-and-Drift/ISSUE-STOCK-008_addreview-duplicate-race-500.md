---
id: ISSUE-STOCK-008
type: issue
severity: Low
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
tags:
  - audit/stock
  - issue
  - race-condition
  - error-handling
---

# ISSUE-STOCK-008 — Race tạo review trùng: check-then-insert không bắt `DbUpdateException` từ unique index → HTTP 500

## Summary
`ProductsController.AddReview` kiểm tra `AnyAsync(UserId, ProductId)` rồi mới insert, không có try/catch. DB có unique index `(UserId, ProductId)` trên `Reviews`. Hai request đồng thời (double-submit/2 tab) cùng vượt check → request sau ném `DbUpdateException` → 500 thay vì thông báo "Bạn đã đánh giá sản phẩm này rồi." [Verified]

## Severity rationale
Low: dữ liệu vẫn đúng (unique index chặn trùng), chỉ là lỗi UX 500 hiếm gặp; tuy nhiên cùng pattern đã được xử lý tử tế ở `HomeController.Subscribe` nên đây là thiếu sót nhất quán. [Verified]

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:137-142`: `var existing = await _db.Reviews.AnyAsync(r => r.UserId == userId && r.ProductId == productId); if (existing) { ... return ...; }`
- `:165-166`: `_db.Reviews.Add(review); await _db.SaveChangesAsync();` — không `try/catch DbUpdateException`.
- Unique index: `AppDbContext.cs:169` `e.HasIndex(r => new { r.UserId, r.ProductId }).IsUnique();`; migration `20260208200952_InitFull.cs:624-627` `unique: true`; snapshot giữ index. [Verified]
- Pattern xử lý đúng tương tự: `HomeController.Subscribe` (`HomeController.cs:88-106`) bắt `DbUpdateException`, `ChangeTracker.Clear()`, trả thông điệp "đã đăng ký" thay vì 500. [Verified]

## Expected vs Actual
- **Expected**: Request thua trong race nhận thông báo thân thiện "Bạn đã đánh giá sản phẩm này rồi." (redirect về Details với `TempData["Error"]`), không có review thứ hai.
- **Actual**: Request thua ném `DbUpdateException` không được xử lý → HTTP 500 (trang lỗi chung), user mất ngữ cảnh.

## Failure scenario & impact
- User bấm "Gửi đánh giá" 2 lần nhanh / mở 2 tab và submit cùng lúc: tab 1 thành công (review pending); tab 2 kiểm tra `AnyAsync` có thể chạy trước khi tab 1 commit → cả hai `SaveChangesAsync`; một request nhận 500; nếu production bật `UseExceptionHandler` user thấy trang lỗi thay vì thông báo.
- Log lỗi nhiễu; không gây dữ liệu sai.

## Drift dimension
Edge cases/data integrity (race) + error handling contract (BE dựa DB unique index nhưng không map lỗi về thông báo nghiệp vụ).

## Recommended fix
- Bọc `SaveChangesAsync` trong `try { ... } catch (DbUpdateException)` → `_db.ChangeTracker.Clear(); TempData["Error"] = "Bạn đã đánh giá sản phẩm này rồi."; return RedirectToAction(nameof(Details), new { id = productId });` (giống pattern `HomeController.Subscribe`).
- Có thể kiểm tra inner exception là unique constraint để không nuốt lỗi DB khác.

## Verification steps
1. Tạo test đồng thời 2 lần insert cùng `(userId, productId)` trên SQLite → 1 thành công, 1 nhận thông báo đã đánh giá, không rơi vào unhandled exception.
2. Manual: double-submit form AddReview → không thấy trang 500, DB chỉ có 1 review.

## Links
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[ISSUE-STOCK-007_addreview-comment-length-unbounded]]
- [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]]
