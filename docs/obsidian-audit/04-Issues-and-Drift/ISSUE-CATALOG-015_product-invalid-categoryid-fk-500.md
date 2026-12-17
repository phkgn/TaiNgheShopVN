---
id: ISSUE-CATALOG-015
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Products/Create.cshtml
  - TaiNgheVN.Web/Views/Products/Edit.cshtml
tags:
  - audit/catalog
  - drift/validation
  - error-handling
---

# ISSUE-CATALOG-015 — `CategoryId` không kiểm tra tồn tại khi Create/Edit → FK violation `DbUpdateException` 500

## Summary
[Verified] `Product.CategoryId` là nullable FK tới `Categories` (`OnDelete SetNull`). `ProductsController.Create/Edit` bind `product.CategoryId` từ select nhưng không kiểm tra category có tồn tại; `DbUpdateException` (SQLite FK constraint) không được bắt trong Create/Edit (Edit chỉ bắt `DbUpdateConcurrencyException`). POST với `CategoryId` không tồn tại (tampered/race khi category vừa bị xóa) → HTTP 500.

## Severity rationale
Low: chỉ xảy ra khi dữ liệu POST không hợp lệ (sửa request hoặc race xóa category giữa lúc mở form và lưu), yêu cầu quyền Admin/Manager; không gây hỏng dữ liệu (FK chặn), nhưng trả 500 thay vì lỗi form thân thiện.

## Evidence
- [Verified] `TaiNgheVN.Infrastructure/Data/AppDbContext.cs` L74-77: `Product.Category` FK `CategoryId`, `OnDelete(DeleteBehavior.SetNull)`. SQLite provider bật FK enforcement mặc định (`Microsoft.Data.Sqlite`); `Foreign Keys` không bị tắt trong connection string (`appsettings.json`) [Verified cấu hình không disable FK].
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` Create L205-233: chỉ kiểm tra `ModelState.IsValid` (Product.CategoryId không có `[Required]`/tồn tại), gán và `AddAsync` + `SaveChangesAsync` không try/catch.
- [Verified] Cùng file Edit L272-462: L350 `existing.CategoryId = product.CategoryId;`; L447-461 chỉ catch `DbUpdateConcurrencyException`.
- [Verified] `Create.cshtml` L31-39 và `Edit.cshtml` L34-42 select category chỉ chứa category hiện có (client-side); không ngăn POST sửa giá trị.
- [Verified] `Areas/Admin/Controllers/CategoriesController.cs` L64-79 xóa category không có product; race có thể xảy ra sau khi form sản phẩm đã mở (category bị xóa trước khi submit) → `CategoryId` gửi lên không còn (nếu select giữ giá trị cũ) hoặc bị set null khi product đang trỏ tới (SetNull) [Unverified khả năng xảy ra race thấp].

## Expected vs Actual
- Expected: kiểm tra `CategoryId == null || await _db.Categories.AnyAsync(c => c.Id == CategoryId)` → thêm `ModelState.AddModelError(nameof(product.CategoryId), ...)`; hoặc bắt `DbUpdateException` và trả lại form kèm thông báo.
- Actual: `CategoryId` rác đi thẳng vào DB; `SaveChangesAsync` ném `DbUpdateException` → 500.

## Failure scenario & impact
1. Admin mở Create/Edit, form hợp lệ; gửi POST với `CategoryId=99999` (category không tồn tại — do sửa request hoặc dữ liệu form cũ sau khi category bị xóa).
2. `SaveChangesAsync` ném `DbUpdateException: FOREIGN KEY constraint failed` → trang lỗi 500, mất dữ liệu đang nhập (không re-render form).
3. Nếu là race xóa category: xử lý bằng thông báo "Danh mục không còn tồn tại, vui lòng chọn lại".

## Drift dimension
Cross-layer validation drift (UI dropdown vs BE/DB FK) + edge-case error handling.

## Recommended fix
- Validate tồn tại `CategoryId` phía server trong Create và Edit trước khi ghi.
- Bọc `SaveChangesAsync` trong try/catch `DbUpdateException` cho cả Create/Edit để re-render form với lỗi thân thiện (không lộ stack trace).
- Có thể thêm `[ForeignKey]`-aware validation hoặc custom validation attribute `[ExistingCategory]` (nhưng cần DbContext → validate ở controller/service).

## Verification steps
1. POST `/Products/Create` hợp lệ nhưng `CategoryId=99999` → trả 200 view kèm lỗi "Danh mục không tồn tại", không tạo bản ghi, không 500.
2. POST `/Products/Edit/{id}` với `CategoryId=99999` → tương tự.
3. Tạo sản phẩm với `CategoryId` rỗng (null) vẫn được chấp nhận.

## Links
- Source rules: [[BR-CATALOG-05_admin-product-write-validation]]
- [[00-Audit-Dashboard]]
