---
id: ISSUE-STOCK-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 13832e2
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Core/Entities/Review.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Products/Details.cshtml
tags:
  - audit/stock
  - issue
  - validation-drift
---

# ISSUE-STOCK-007 — `AddReview` không validate độ dài `comment` (≤ 1000) ở server; `[StringLength]`/`maxlength` chỉ là client, SQLite không enforce

## Summary
`ProductsController.AddReview` bind `comment` là tham số rời (không qua model validation / không kiểm `ModelState`), chỉ `Trim()` rồi lưu. `Review.Comment` có `[StringLength(1000)]` và `AppDbContext` đặt `HasMaxLength(1000)`, nhưng EF Core/SQLite không chặn độ dài khi insert. Chỉ UI có `maxlength="1000"`; POST trực tiếp lưu được comment > 1000 ký tự. [Verified]

## Severity rationale
Medium: vi phạm contract dữ liệu (entity/DB model/UI) và có thể lạm dụng lưu nội dung rất lớn vào DB (phình dữ liệu, admin list cắt 100 ký tự nhưng storefront render toàn bộ, phá layout); chưa phải XSS vì Razor encode. [Verified]

## Evidence
- `TaiNgheVN.Web/Controllers/ProductsController.cs:134-168`: signature `AddReview(int productId, int rating, string? comment)`; L149-153 chỉ validate `rating`; L160 `Comment = comment?.Trim()`; L165-166 `_db.Reviews.Add(review); await _db.SaveChangesAsync();` — không check `comment.Length`, không check `ModelState`.
- `TaiNgheVN.Core/Entities/Review.cs:18-19`: `[StringLength(1000, ...)] public string? Comment` — DataAnnotations không tự chạy khi controller không validate model.
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:168`: `e.Property(r => r.Comment).HasMaxLength(1000);` — trên SQLite là `TEXT` không ràng buộc độ dài (`Migrations/AppDbContextModelSnapshot.cs` Comment `HasMaxLength(1000)` chỉ là metadata EF), nên insert > 1000 thành công.
- UI: `TaiNgheVN.Web/Views/Products/Details.cshtml:452` chỉ có `maxlength="1000"` ở textarea (client-side, bỏ qua bằng curl/DevTools).
- Hiển thị: `Details.cshtml:492-495` render toàn bộ `review.Comment`; Admin `Views/Reviews/Index.cshtml:74-76` cắt 100 ký tự — độ dài thực có thể vượt xa giới hạn thiết kế.
- Không có test review trong `TaiNgheVN.Tests`. [Verified]

## Expected vs Actual
- **Expected**: Mọi request `comment` > 1000 ký tự (sau Trim) bị từ chối với thông báo lỗi tiếng Việt giống các ràng buộc khác; DB/model không bao giờ chứa comment vượt 1000.
- **Actual**: Comment 100.000 ký tự được lưu thành công, trả "Cảm ơn bạn đã đánh giá!".

## Failure scenario & impact
- User đã mua sản phẩm (hoặc script) POST `comment` dài vài MB → DB SQLite phình to, trang `Products/Details` render khối text khổng lồ cho mọi khách, admin moderation khó đọc; vi phạm `[StringLength]` contract đã tuyên bố trong entity.
- Nếu sau này đổi DB sang SQL Server/Npgsql có enforce max length → request vượt sẽ ném lỗi 500 thay vì thông báo thân thiện (drift giữa môi trường). [Unverified/Assumed cho DB khác]

## Drift dimension
Cross-layer contract/validation drift (UI maxlength vs BE không validate vs DB không enforce) + edge cases (unbounded input).

## Recommended fix
- Trong `AddReview`: trim trước, sau đó `if (comment is not null && comment.Length > 1000) { TempData["Error"] = "Nhận xét tối đa 1000 ký tự."; return RedirectToAction(...); }` (hoặc dùng DTO/ViewModel với `[StringLength(1000)]` + `ModelState.IsValid`, đồng bộ với các form khác).
- Chuẩn hóa `comment` rỗng sau trim thành `null`.
- Cân nhắc thêm validation `productId` (xem ISSUE-STOCK-009) và bắt `DbUpdateException` (ISSUE-STOCK-008) trong cùng lần sửa.
- Thêm unit/integration test cho length 1000 (pass) và 1001 (bị từ chối, không tạo row).

## Verification steps
1. Login user đủ điều kiện, POST `/Products/AddReview` với `comment` = 1001 ký tự → không có row mới (hoặc báo lỗi rõ) và không 500.
2. POST với 1000 ký tự → thành công.
3. POST với `comment` = 500.000 ký tự → bị từ chối, không lưu.

## Links
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[ISSUE-STOCK-008_addreview-duplicate-race-500]]
- [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]]
- Resolved by: [[ISSUE-DB-016_length-limits-not-enforced]]

> **Resolved by [[ISSUE-DB-016_length-limits-not-enforced]]** — cùng fix `13832e2` (batch wave 19): `Review.Comment` giới hạn 1000 ký tự qua annotation/`TextLimit`/controller/views (cùng đợt rà toàn bộ length limits); xem `## Fix Verification` trong canonical.
