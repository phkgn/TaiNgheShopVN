---
id: ISSUE-STOCK-008
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: aea03c0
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

## Fix Verification
- **Status:** fixed (batch wave 21) · **fix_commit:** `aea03c0` · **red_commit:** `32e2698` · **baseline:** `d371f6e` (branch `fix/review-race`) · **integrator HEAD:** `740141f`.
- **Root cause:** `ProductsController.AddReview` check duplicate rồi insert không bắt race unique `(UserId, ProductId)` → 2 request đồng thời ném `DbUpdateException` 500 thay vì thông báo đã đánh giá.
- **Fix tóm tắt:** thêm `DuplicateReviewMessage` const dùng chung pre-check + catch; `AddReview` bọc `SaveChangesAsync` catch `DbUpdateException` chỉ khi `IsReviewUniqueConstraintViolation` (walk exception chain: `SqliteException` error 19 + message "UNIQUE constraint failed" + cả "Reviews.UserId" và "Reviews.ProductId") → `ChangeTracker.Clear`, log warning, `TempData["Error"] = DuplicateReviewMessage` ("Bạn đã đánh giá sản phẩm này rồi."), redirect `Details(id=productId)`, không set Success, không thêm row trùng; lỗi FK/unique constraint khác (Reviews.Id) không match → propagate như cũ; giữ comment length (DB-016)/purchase/rating checks.
- **Files changed (2):** `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_STOCK-008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `32e2698` (chỉ thêm test file) — red proof bởi code inspection + interceptor barrier deterministic; HEAD → 6/6 pass.
  - Targeted `AuditFix_ISSUE_STOCK_008` (worktree, real file SQLite `MigrateAsync` + interceptor pause after AnyAsync before INSERT) → Total 6, Passed 6, Failed 0, Skipped 0; related 407/407 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1280, Failed 0, Skipped 0, Total 1280; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 21 (seq 896, HEAD `740141f`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1298, Failed: 0, Skipped: 0, Total: 1298` (+24 từ batch 20); 24 migrations coherent incl `20261218152724_AddOrderPaymentExpiresAtUtc`; `has-pending-model-changes` EXIT 0; fresh DB migrate 24/24, no-op, down to `20261218121817_AddChatMessageUserForeignKeys`, re-up; Web DB 11 applied + 13 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 869) · critic-7 PASS (seq 871) · integrator-4 batch wave 21 PASS (seq 896) · coordinator duyệt (seq 897).
- **Residual (non-blocking):** `IsReviewUniqueConstraintViolation` phụ thuộc message SQLite ("UNIQUE constraint failed" + "Reviews.UserId" + "Reviews.ProductId") — provider khác cần adapter; catch chỉ unique đúng cột (FK/unique khác propagate — test phủ); race test dùng interceptor barrier deterministic; `ChangeTracker.Clear()` xóa mọi tracked entity của request (an toàn vì AddReview chỉ có review); check pre-check duplicate + race catch giữ 2 lớp; redirect Details với TempData Error; không đổi view/JS.
