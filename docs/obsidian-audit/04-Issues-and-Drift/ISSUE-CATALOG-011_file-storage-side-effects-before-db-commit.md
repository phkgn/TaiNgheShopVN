---
id: ISSUE-CATALOG-011
type: issue
severity: Medium
status: open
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
