---
id: ISSUE-ADMIN-017
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 28144c3
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileStorageService.cs
  - TaiNgheVN.Core/Interfaces/IFileStorageService.cs
tags:
  - audit/admin
  - audit/issue
  - drift/data-integrity
  - dimension/data-integrity
---

# ISSUE-ADMIN-017 — Banner xóa file ảnh trước khi commit DB (Edit/Delete), lưu file trước khi tạo row (Create)

## Summary
Trong `BannersController.Edit`, khi upload ảnh mới controller lưu file mới rồi **xóa file ảnh cũ ngay** trước khi gọi `SaveChangesAsync`. Trong `Delete`, controller xóa file ảnh trước rồi mới xóa row. Trong `Create`, file được lưu trước khi `Add/SaveChanges`. Không có bước bù trừ: nếu `SaveChangesAsync` lỗi (DB lock/concurrency/disk), DB vẫn trỏ tới `ImageUrl` đã bị xóa (ảnh hỏng 404) hoặc còn row trỏ file đã mất; ngược lại file mới trở thành rác mồ côi.

## Severity rationale
**Low** — chỉ xảy ra khi `SaveChanges` thất bại giữa chừng; hậu quả là ảnh banner 404 hoặc file rác, không mất dữ liệu DB/không rò quyền; banner hiện chưa render (ISSUE-ADMIN-015) nên tác động UI tạm thời thấp.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs:96-109` — `if (imageFile...) { newUrl = await TrySaveUploadAsync(imageFile); ... if (!string.IsNullOrEmpty(existing.ImageUrl)) await _fileStorage.DeleteFileAsync(existing.ImageUrl); existing.ImageUrl = newUrl; } await _db.SaveChangesAsync();` [Verified].
- `:115-124` (`Delete`) — `if (!string.IsNullOrEmpty(banner.ImageUrl)) await _fileStorage.DeleteFileAsync(banner.ImageUrl); _db.Banners.Remove(banner); await _db.SaveChangesAsync();` [Verified].
- `:59-67` (`Create`) — upload trước (`TrySaveUploadAsync` L61) → `_db.Banners.Add(banner); SaveChangesAsync();`; nếu SaveChanges throw không xóa file vừa lưu [Verified].
- `:32-52` `TrySaveUploadAsync` gọi `_fileStorage.SaveFileAsync(..., "banners")` sau `UploadValidator.Validate` [Verified].
- `IFileStorageService` (`Core/Interfaces/IFileStorageService.cs`) — có `SaveFileAsync`/`DeleteFileAsync`; không có transaction/file rollback [Verified].
- `Program.cs:187` — `AddScoped<IFileStorageService, LocalFileStorageService>()` (file trên disk) [Verified].

## Expected vs Actual
- **Expected:** thực hiện thay đổi DB trước (hoặc trong transaction); chỉ xóa file cũ sau khi `SaveChanges` thành công; nếu `SaveChanges` fail thì xóa file mới vừa lưu (compensate); Delete: xóa row + commit rồi mới xóa file (hoặc đưa file vào cleanup queue).
- **Actual:**
  - Edit: file cũ bị xóa trước; DB lỗi → row vẫn giữ URL cũ (file đã mất) → ảnh 404; file mới đã lưu nhưng không được DB tham chiếu (rác).
  - Delete: file bị xóa trước; DB lỗi → row vẫn tồn tại với URL file đã mất.
  - Create: DB lỗi → file upload mồ côi trên disk.

## Failure scenario & impact
1. Admin sửa banner, upload ảnh mới; `SaveChangesAsync` gặp `database is locked` (SQLite đang bị request khác giữ) → HTTP 500.
2. File ảnh cũ đã bị xóa; DB vẫn trỏ `ImageUrl` cũ; admin mở lại banner thấy ảnh vỡ, không khôi phục được ảnh cũ.
3. Thư mục uploads tích tụ file mới không dùng; backup DB trỏ file không tồn tại.

## Drift dimension
Data integrity/transaction boundary (file system ngoài DB) + edge-case failure handling.

## Recommended fix
- Edit: `SaveChangesAsync` trước khi xóa file cũ; nếu SaveChanges throws → xóa file mới (best-effort try/catch) và trả lỗi; giữ file cũ nguyên.
- Delete: commit xóa row trước, sau đó xóa file (nếu xóa file lỗi, log và chấp nhận orphan/cleanup job).
- Create: nếu SaveChanges throws → xóa file vừa lưu trong catch; hoặc lưu file sau khi tạo row (nhưng cần URL trước? Có thể lưu file trước rồi compensate).
- Thêm test/integration với `IFileStorageService` mock + DbContext lỗi để kiểm tra không mất ảnh cũ/không để rác.

## Verification steps
1. Giả lập `SaveChangesAsync` throw trong Edit (ví dụ đóng DbContext/khóa DB) khi đang thay ảnh: kiểm tra file ảnh cũ còn tồn tại, DB giữ `ImageUrl` cũ.
2. Delete với lỗi DB: row và file cùng còn (retry được).
3. Create với lỗi DB: thư mục `wwwroot/user-uploads/banners` không có file mới.

## Links
- Source rule: [[BR-ADMIN-08_banner-management-and-display]]
- Related: [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `28144c3` · **red_commit:** `95f5aa5` · **baseline:** `04abf31` (branch `fix/banner-file-safety`) · **integrator HEAD:** `92e854a`.
- **Root cause:** `BannersController` lưu/xóa file banner trước khi DB commit, không transaction/compensation → DB fail để lại file orphan hoặc mất ảnh banner cũ; cùng class drift với CATALOG-011 (Products) đã sửa.
- **Fix tóm tắt:** Create: transaction relational bọc upload + Banner + audit, lỗi rollback + best-effort xóa file mới; Edit: giữ `oldImageUrl` tới sau commit (chỉ xóa sau `Commit` thành công), compensate xóa file mới khi upload/DB/audit fail, giữ file cũ + DB row; Delete: xóa row + audit (1 `SaveChanges`) TRƯỚC rồi mới xóa file best-effort (file delete lỗi chỉ log, action vẫn thành công); helper `DeleteFilesBestEffortAsync`/`RollbackQuietlyAsync` + optional `ILogger<BannersController>?` (DI resolve, 4-arg ctor giữ backward-compatible); giữ schedule validation ADMIN-016, auth/CSRF/atomic audit/cache invalidation.
- **Files changed (2):** `TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_ADMIN-017_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `95f5aa5` (chỉ thêm test file) — red proof bởi code inspection + test dùng SQLite trigger; fix chỉnh 1 assertion `Edit_Success` từ `"new-edit-ok.jpg"` → `Path.GetFileName(newUrl)` (đúng vì `LocalFileStorageService` sinh `Guid:N` + ext; vẫn assert 1 file + khớp URL) — không weaken.
  - Targeted `AuditFix_ISSUE_ADMIN_017` (worktree) → Total 10, Passed 10, Failed 0, Skipped 0; related 111/111 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 933, Failed 0, Skipped 0, Total 933.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 670) · critic-7 PASS (seq 679) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Residual (non-blocking):** cleanup file best-effort log-only (có thể còn orphan file nếu xóa lỗi; legacy ctor logger null → silent); commit ambiguity (commit throw sau khi DB commit có thể xóa file mới trong catch — rare); file IO nằm trong transaction `Serializable` (upload chậm giữ write lock); non-relational fallback không atomic; Delete row DB trước file sau → nếu file xóa lỗi, banner row mất nhưng file còn (orphan, logged); test view/controller, không browser.
