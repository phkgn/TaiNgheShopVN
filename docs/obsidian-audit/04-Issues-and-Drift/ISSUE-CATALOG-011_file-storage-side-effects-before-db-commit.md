---
id: ISSUE-CATALOG-011
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: b475643
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileStorageService.cs
  - TaiNgheVN.Core/Entities/Product.cs
tags:
  - audit/catalog
  - data-integrity
  - transaction
---

# ISSUE-CATALOG-011 — Thao tác file ảnh (lưu/xóa) thực hiện trước `SaveChangesAsync`; DB rollback để lại file mồ côi hoặc ảnh hỏng

## Summary
[Verified] Trong `ProductsController.Edit` và `DeleteConfirmed`/`Create`, controller ghi file mới hoặc xóa file cũ trên đĩa **trước** khi DB `SaveChangesAsync` thành công (và không có transaction/compensation cho file). Nếu DB fail (optimistic concurrency `ConcurrencyStamp`, SKU/FK, lỗi IO DB), file cũ đã mất trong khi DB vẫn trỏ tới, hoặc file mới mồ côi; riêng Edit còn xóa file trước khi SaveChanges nên `DbUpdateConcurrencyException` (được bắt và redirect) vẫn để lại hậu quả file.

## Severity rationale
Medium: gây ảnh hỏng/404 trên storefront và rác dung lượng đĩa; xảy ra với các luồng lỗi đã biết (concurrency conflict khi 2 admin sửa cùng sản phẩm, upload lỗi sau khi xóa file cũ, xóa sản phẩm có FK Restrict). Không mất dữ liệu DB nhưng phá tính nhất quán DB↔storage.

## Evidence
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` Edit L338-461:
  - L355-366: nếu có `imageFile` mới → `TrySaveUploadAsync` ghi file mới; `if (!string.IsNullOrEmpty(existing.ImageUrl)) await _fileStorage.DeleteFileAsync(existing.ImageUrl);` xóa file cũ; gán `existing.ImageUrl = newUrl` — tất cả trước `SaveChangesAsync` (L450).
  - L376-384: xóa ảnh gallery: `await _fileStorage.DeleteFileAsync(img.ImageUrl); _db.ProductImages.Remove(img);` trước SaveChanges.
  - L387-400: ghi file gallery mới vào đĩa trước SaveChanges.
  - L447-461: `try { await _repo.SaveChangesAsync(); ... } catch (DbUpdateConcurrencyException) { TempData["Error"] = ...; return RedirectToAction(...); }` — redirect lỗi nhưng **không khôi phục file** đã xóa/đã ghi.
- [Verified] `Create` L221-233: ghi file ảnh chính trước `_repo.AddAsync` + `SaveChangesAsync`; nếu SaveChanges fail (DB lỗi/FK) file mồ côi.
- [Verified] `DeleteConfirmed` L510-522: xóa file ảnh chính + gallery trước `SaveChangesAsync` (kết hợp [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] → ảnh mất dù DB rollback).
- [Verified] `TaiNgheVN.Infrastructure/Services/LocalFileStorageService.cs` L25-50 ghi file ngay, L52-68 xóa file ngay; không có cơ chế transaction/outbox/cleanup mồ côi.

## Expected vs Actual
- Expected: DB commit thành công trước rồi mới xóa file cũ / sau đó ghi file (hoặc lưu file mới với tên mới, commit DB, rồi mới xóa file cũ); nếu DB fail, rollback không để lại thay đổi file; lỗi upload phải không phá ảnh hiện tại.
- Actual: file cũ bị xóa trước commit; concurrency conflict → DB vẫn giữ URL cũ nhưng file cũ đã mất (404 ảnh). File mới đã ghi có thể mồ côi. Ngược lại nếu ghi file mới lỗi giữa chừng sau khi xóa file cũ thì tệ hơn.

## Failure scenario & impact
1. Admin A và B cùng mở Edit sản phẩm có ảnh `old.jpg`. A lưu trước (thành công). B đổi ảnh + lưu: B ghi file `newB.jpg`, **xóa `old.jpg`** (có thể A vừa thay ảnh?), commit DB ném `DbUpdateConcurrencyException` (stamp cũ) → controller bắt và redirect với thông báo "Sản phẩm đã bị người khác chỉnh sửa".
2. DB vẫn giữ URL ảnh hiện tại (do A) nhưng file đó có thể đã bị B xóa nếu trùng `existing.ImageUrl` cũ → ảnh 404 trên storefront; `newB.jpg` mồ côi trên đĩa.
3. Xóa gallery tương tự: file bị xóa trên đĩa nhưng `SaveChangesAsync` fail → DB vẫn có row ProductImage trỏ file mất.

## Drift dimension
Data integrity / transaction boundary (DB vs filesystem side effects) + concurrency.

## Recommended fix
- Đổi thứ tự: ghi file mới với tên unique → cập nhật DB + `SaveChangesAsync` → sau khi commit thành công mới xóa file cũ (best-effort, log lỗi); với xóa gallery cũng xóa row DB + commit rồi mới xóa file.
- Không xóa file cũ khi upload mới thất bại; giữ file mới nếu DB fail để job dọn orphan (hoặc xóa file mới trong catch).
- Có thể dùng outbox/cleanup job cho file mồ côi.

## Verification steps
1. Mô phỏng concurrency: hai POST Edit với cùng `ConcurrencyStamp`, request thứ hai đổi ảnh → nhận thông báo conflict; kiểm tra file ảnh mà DB đang trỏ tới vẫn tồn tại; không có file mới mồ côi (hoặc được dọn).
2. Simulate SaveChanges fail sau khi upload ảnh mới (ví dụ SKU trùng) → ảnh cũ của sản phẩm còn nguyên.
3. Xóa sản phẩm thành công → file bị xóa sau commit; DB không còn row ProductImage.

## Links
- Source rules: [[BR-CATALOG-05_admin-product-write-validation]]
- Related: [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 10) · **fix_commit:** `b475643` · **red_commit:** `6cd92fd` · **baseline:** `e81a3ea` (branch `fix/catalog-file`, worktree `fix-catalog-file`) · **merge HEAD:** `6725c96`.
- **Root cause:** `ProductsController` ghi file upload mới và xóa file cũ (main/gallery) TRƯỚC khi DB `SaveChanges`/commit, không transaction compensation; `Create` lưu product trước khi commit gallery; `Edit` xóa file trước khi concurrency check có thể fail; `DeleteConfirmed`/`DeleteGalleryImage` xóa file trước khi DB delete thành công → DB fail để lại file orphan hoặc mất ảnh cũ.
- **Fix tóm tắt:** lưu file mới với unique name trước, track `newlySavedFiles`; `Create` bọc upload + product + gallery trong transaction relational `Serializable`, lỗi → rollback + best-effort xóa `newlySavedFiles` + rethrow; `Edit` giữ file cũ tới sau commit (`filesToDeleteAfterCommit`, chỉ xóa sau `CommitAsync` thành công), compensate xóa file mới khi `DbUpdateConcurrencyException`/DB fail, concurrency conflict vẫn clear tracker + redirect message; `DeleteConfirmed`/`DeleteGalleryImage` xóa DB row trước, sau đó xóa file best-effort (log warning, không mask DB error); `DeleteFilesBestEffortAsync` dedupe/skip blank/catch per-file; `RollbackQuietlyAsync` log rollback error; `LocalFileStorageService`/`UploadValidator`/auth/antiforgery/wave2 sale validation/DB-002/STOCK-004 flows giữ nguyên; constructor overload tương thích test cũ + DI inject `ILogger`.
- **Files changed (2):** `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-011_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `6cd92fd` (chỉ thêm test file) — red rerun độc lập seq 504 → **6 failed / 4 passed** (Create insert fail chưa xóa main; Create gallery fail chưa rollback/xóa; Edit concurrency mất file cũ/giữ file mới; Edit update fail; DeleteConfirmed DB fail mất file; DeleteGalleryImage DB fail mất file; 4 pass = success-path guards); HEAD → 10/10 pass.
  - Targeted `AuditFix_ISSUE_CATALOG_011` (worktree, real SQLite `MigrateAsync` trigger `RAISE ABORT/IGNORE` + real `LocalFileStorageService` temp webroot) → Total 10, Passed 10, Failed 0, Skipped 0; related (`CATALOG-011 + STOCK-004 + CATALOG-001/002 + DB-011 guard`) → 64/64 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 683, Failed 0, Skipped 0, Total 683; không migration/model change; `has-pending-model-changes` EXIT 0.
  - Integrator wave 10 (seq 521, HEAD `6725c96`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 736, Failed: 0, Skipped: 0, Total: 736` (+63 từ wave 9); 19 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 498) · critic-8 PASS (seq 504) · integrator-4 wave 10 PASS (seq 521) · coordinator duyệt (seq 522).
- **Residual (non-blocking):** `BannersController` vẫn lưu/xóa file banner trước DB commit (cùng class drift, tracked riêng [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]] — ngoài scope); `DeleteFilesBestEffortAsync` cố ý nuốt/log lỗi xóa → có thể còn file orphan (không retry/outbox; legacy constructor `ILogger` null nên lỗi silent); deferred deletion không check URL còn được row/main khác tham chiếu (dựa unique URL từ `LocalFileStorageService`, pre-existing assumption); commit ambiguity (CommitAsync throw sau khi DB thực sự commit có thể xóa file mới trong catch — rare provider/IO edge); file IO nằm trong transaction `Serializable` (upload chậm giữ SQLite write lock lâu hơn); Create/Edit DB/IO lỗi bất ngờ vẫn rethrow 500 sau cleanup; file ghi dở trước IO exception trong `SaveFileAsync` không nằm trong `newlySavedFiles` (chỉ URL trả về được track).
