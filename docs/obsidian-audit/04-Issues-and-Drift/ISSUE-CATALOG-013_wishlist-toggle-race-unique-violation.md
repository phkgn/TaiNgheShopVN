---
id: ISSUE-CATALOG-013
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 694fe9b
source_files:
  - TaiNgheVN.Web/Controllers/WishlistController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/catalog
  - race-condition
  - error-handling
---

# ISSUE-CATALOG-013 — Wishlist Toggle/ToggleJson check-then-insert: request đồng thời gây `DbUpdateException` (500) thay vì idempotent

## Summary
[Verified] `WishlistController.Toggle` và `ToggleJson` đọc `FirstOrDefaultAsync(UserId, ProductId)` rồi mới quyết định Remove/Add. Unique index `(UserId, ProductId)` (`AppDbContext.cs` L151) bảo vệ dữ liệu, nhưng khi 2 request đồng thời (double-click/retry AJAX) cùng thấy chưa có và cùng Add, một request sẽ ném `DbUpdateException` (unique constraint) không được bắt → HTTP 500 (hoặc lỗi JSON). Kết quả cuối cùng là 1 dòng (đúng dữ liệu) nhưng trải nghiệm/lỗi không xử lý.

## Severity rationale
Low: không hỏng dữ liệu (unique index bảo vệ), hiếm nhưng tái hiện được bằng double-click; trả 500 thay vì xử lý idempotent.

## Evidence
- [Verified] `TaiNgheVN.Web/Controllers/WishlistController.cs` L46-65 `Toggle`: `var existing = await _db.WishlistItems.FirstOrDefaultAsync(w => w.UserId == userId && w.ProductId == productId); if (existing is not null) Remove else Add(...); await _db.SaveChangesAsync();` — không bắt `DbUpdateException`, không transaction/khóa.
- [Verified] Cùng file L81-85 `ToggleJson`: cùng pattern `FirstOrDefaultAsync` → `Add` → `SaveChangesAsync()`; trả `Json(new { success = true, ... })` sau đó.
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L148-162: `e.HasIndex(w => new { w.UserId, w.ProductId }).IsUnique();`.
- [Verified] View/Card gọi `ToggleJson` qua JS (`wwwroot/js/site.js` L659-679) và form `Toggle` (`Details.cshtml` L324-332) không disable nút trong lúc chờ.

## Expected vs Actual
- Expected: thao tác toggle idempotent/chịu race: bắt `DbUpdateException` và quy về trạng thái đã tồn tại (coi như removed/added theo ý nghĩa request, hoặc trả `success:false` thân thiện), hoặc dùng transaction/upsert; UI không nhận 500.
- Actual: request thứ hai ném `DbUpdateException` chưa xử lý → 500; client `ToggleJson` `res.json()` trên HTML lỗi 500 có thể fail im lặng trong `site.js`.

## Failure scenario & impact
1. User double-click icon yêu thích trên card (2 POST `/Wishlist/ToggleJson` gần đồng thời).
2. Cả hai đọc `existing = null`; cả hai insert cùng `(UserId, ProductId)`.
3. Một request thành công; request kia ném `DbUpdateException` (UNIQUE constraint failed) → HTTP 500; UI có thể hiện trạng thái không rõ (đã thêm hay chưa).
4. Retry sau đó thì chạy bình thường (do đã có bản ghi) — lỗi tạm thời.

## Drift dimension
Edge cases/data integrity (race) + error handling.

## Recommended fix
- Bắt `DbUpdateException` tại các action toggle: nếu lỗi unique → xử lý như đã tồn tại (hoặc trả JSON success với trạng thái suy ra từ DB) thay vì để 500.
- Có thể dùng try Add → catch unique → remove; hoặc transaction + kiểm tra lại.
- Disable button/loading state phía FE trong lúc chờ để giảm double submit.

## Verification steps
1. Gửi 2 POST song song `/Wishlist/ToggleJson` cùng product/user và cùng anti-forgery token (script/test) → không request nào trả 500; cuối cùng DB có tối đa 1 bản ghi.
2. Test tương tự với `/Wishlist/Toggle`: trả redirect hợp lệ, không lỗi 500.

## Links
- Source rules: [[BR-CATALOG-06_wishlist-compare-ownership]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `694fe9b` · **red_commit:** `1a8dc28` · **baseline:** `8a68459` (branch `fix/wishlist-race`) · **integrator HEAD:** `33939b9`.
- **Root cause:** `WishlistController.Toggle`/`ToggleJson`/`Remove` check-then-insert/delete không bắt race unique constraint `(UserId, ProductId)` → 2 request đồng thời có thể ném `DbUpdateException` 500 thay vì hội tụ idempotent.
- **Fix tóm tắt:** helper dùng chung `ToggleWishlistItemAsync`: có row → Remove + SaveChanges, catch `DbUpdateConcurrencyException` (concurrent delete) → clear tracker + trả `Any` (false) idempotent; chưa có → Add + SaveChanges, chỉ catch `DbUpdateException` khi `IsWishlistUniqueViolation` (walk inner chain: `SqliteException` error 19 + "UNIQUE constraint failed" + "WishlistItems") → clear tracker + đọc lại `Any` (true nếu row đã tồn tại, cả 2 concurrent add trả success=true/add=true với 1 row); non-unique errors propagate; `Toggle`/`ToggleJson`/`Remove` dùng chung; giữ ownership `UserId == current`, unique index hiện có, auth/antiforgery.
- **Files changed (2):** `TaiNgheVN.Web/Controllers/WishlistController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_CATALOG_013_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `1a8dc28` (chỉ thêm test file) — red proof bởi code inspection: baseline unique violation ném 500; HEAD → 8/8 pass (concurrent real file/barriers).
  - Targeted `AuditFix_ISSUE_CATALOG_013` (worktree) → Total 8, Passed 8, Failed 0, Skipped 0; related 97/97 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1023, Failed 0, Skipped 0, Total 1023; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 741) · critic-7 PASS (seq 745) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** `IsWishlistUniqueViolation` phụ thuộc message SQLite ("UNIQUE constraint failed" + table) — provider khác cần adapter; concurrent toggle Add+Remove vẫn có thể trả trạng thái theo thời điểm đọc lại (eventual convergence, không linearizable); unique index không đổi; test concurrency dùng file SQLite + barrier (real); không đổi UI/JS wishlist.
