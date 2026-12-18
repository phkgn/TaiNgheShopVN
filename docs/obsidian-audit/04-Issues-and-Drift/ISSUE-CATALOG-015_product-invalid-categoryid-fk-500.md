---
id: ISSUE-CATALOG-015
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 845e9e4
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

## Fix Verification
- **Status:** fixed (batch wave 20) · **fix_commit:** `845e9e4` (rework; prior `f366835`) · **red_commit:** `f253432` + rework `09df3d8` · **baseline:** `a396040` (branch `fix/category-fk`) · **integrator HEAD:** `d371f6e`.
- **Root cause:** Admin Products Create/Edit bind `Product.CategoryId` không kiểm tra tồn tại (FK `Restrict`) → `DbUpdateException` 500; không bắt FK race/rollback/cleanup; Edit view không có validation message cho `CategoryId`.
- **Fix tóm tắt:** `ProductsController` thêm `CategoryNotFoundMessage` + `ValidateCategoryExistsAsync` (non-null `CategoryId`, `AsNoTracking().AnyAsync`) + `AddModelErrorOnce(nameof(Product.CategoryId))`, gọi ở Create (sau metadata/sale validation, trước ModelState check) và Edit (sau existing/concurrency/sale checks, trước variant validation); bắt FK race `DbUpdateException` trong transaction try/catch Create + Edit catch chain (trước generic): rollback, xóa `newlySavedFiles`, `ChangeTracker.Clear`, log warning, `AddModelErrorOnce`, reload categories, trả `View(product)` (Edit còn `PopulateEditImagesAsync`); Create.cshtml thêm `asp-validation-for CategoryId` + `selected="@(Model?.CategoryId == c.Id)"` (null-safe), Edit.cshtml thêm `asp-validation-for CategoryId`.
- **Files changed (4):** `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Web/Views/Products/Create.cshtml`, `TaiNgheVN.Web/Views/Products/Edit.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_CATALOG_015_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-med-b REJECT seq 848: fix đầu thêm `Model.CategoryId` trong Create.cshtml nhưng GET `/Products/Create` trả `View()` không model (`ViewData.Model == null`) → NullReferenceException 500 khi render admin "Thêm sản phẩm". Rework red `09df3d8` / fix `845e9e4`: đổi `Model?.CategoryId` (null-safe), giữ binding selection khi POST re-render; thêm regression test gọi GET Create() assert ViewResult + categories + Create view null-safe + regex kiểm tra `Model\??\.CategoryId`; prover-med-b final PASS seq 853; critic-8 PASS seq 856.
- **Commands + raw result:**
  - Red `f253432` (chỉ thêm test file); rework red `09df3d8` fail test null-model; targeted `AuditFix_ISSUE_CATALOG_015` (worktree) → Total 10, Passed 10, Failed 0, Skipped 0; related 219/219 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1233, Failed 0, Skipped 0, Total 1233; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 20 (seq 862, HEAD `d371f6e`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148` — line shift), `Passed: 1274, Failed: 0, Skipped: 0, Total: 1274` (+51); 23 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS recheck (seq 853; sau reject seq 848 → rework `845e9e4`) · critic-8 PASS (seq 856) · integrator-4 batch wave 20 PASS (seq 862) · coordinator duyệt (seq 863).
- **Residual (non-blocking):** `ValidateCategoryExistsAsync` thêm 1 query AnyAsync mỗi Create/Edit (bounded); FK race vẫn có thể xảy ra giữa validation và SaveChanges → được catch `DbUpdateException` FK SQLite (không phải mọi `DbUpdateException` đều là FK — catch theo loại FK); `Create.cshtml` null-safe `Model?.` cần giữ cho mọi field mới (baseline `Model?.SaleEndDate` pattern); `ProductsController.Edit` transaction STOCK-004/DB-002 giữ nguyên; view test source/reflection controller, không browser E2E; redirect khi Create GET null model vẫn `View()` với categories (client render dropdown).
