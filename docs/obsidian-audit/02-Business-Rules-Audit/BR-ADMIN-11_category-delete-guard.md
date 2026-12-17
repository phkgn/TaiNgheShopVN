---
id: BR-ADMIN-11
type: business-rule
severity: Info
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/CategoriesController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/Category.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Categories/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Categories/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Categories/Edit.cshtml
tags:
  - audit/admin
  - audit/business-rule
  - area/categories
---

# BR-ADMIN-11 — Ràng buộc xóa danh mục & đồng bộ khóa ngoại Product

## Rule statement
Không cho xóa danh mục còn sản phẩm trực thuộc; muốn xóa phải chuyển sản phẩm sang danh mục khác trước. Quy tắc BE phải chặt hơn hoặc bằng hành vi FK DB (không để DB tự `SetNull` gây mất phân loại âm thầm).

## Source of truth
- `CategoriesController`: `[Authorize(Roles="Admin,Manager")]` L9–10; `Index` L16–24 (đếm `c.Products.Count`); `Create` L28–35; `Edit` L45–61; `Delete` L64–80.
- `AppDbContext` Product → Category: `HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.SetNull)` (khối Product, khoảng L~62–69); `Category.Name` required max 100, `Description` max 500.
- `Core/Entities/Category.cs`; views `Categories/Index.cshtml` (badge số sản phẩm), `Create/Edit` (Name/SortOrder/Description, không có ImageUrl).

## Cross-layer matrix
| Layer | Evidence | Verdict |
|---|---|---|
| UI | `Views/Categories/Index.cshtml` hiển thị badge `@counts.GetValueOrDefault(cat.Id, 0) sản phẩm` và nút xóa cho mọi category; confirm dialog. | [Verified] UI không chặn sớm (nút vẫn bấm được) nhưng BE trả thông báo rõ qua TempData["Error"]; chấp nhận được. |
| FE | Không JS riêng; HTML `required`/maxlength theo DataAnnotations `[Required]`, `[StringLength]`. | [Verified] Khớp annotation. |
| API | Không có API admin categories. | n/a |
| BE | `Delete` L67–74: nạp `Include(c => c.Products)`, nếu `Products.Any()` → set TempData Error + redirect, **không** xóa; ngược lại `Remove + SaveChanges` (L76–77). `Create/Edit` check `ModelState.IsValid` (L32, L50). | [Verified] Guard đúng; không dựa vào FK SetNull. |
| DB | FK `CategoryId` nullable + OnDelete SetNull; không còn check constraint số sản phẩm. | [Verified] DB cho phép null hóa nếu xóa trực tiếp ngoài app — app guard ngăn đường UI. |

## Consistency verdict
[Verified] **Nhất quán** giữa UI thông báo, BE guard và số đếm:
- `Index` đếm sản phẩm theo `c.Products.Count` (L18–21) khớp dữ liệu `Delete` kiểm tra (L67–70).
- Khi category còn sản phẩm, `Delete` từ chối kèm hướng dẫn chuyển sản phẩm (L72) — không có đường app nào khác xóa category.
- `Edit` chỉ cập nhật `Name`, `Description`, `SortOrder` (L55–57), không ghi đè `ImageUrl`/`Products`; đúng với view không có các field đó.

## Gaps/edge cases
- **Race** (thấp): `Delete` đọc `Products.Any()` rồi xóa; nếu một request khác đồng thời gán `Product.CategoryId = id` (admin Products/Edit), FK `SetNull` sẽ null hóa âm thầm thay vì chặn — DB không ngăn được với `SetNull`. [Verified cơ chế; khó tái hiện do SQLite serialize ghi]
- `ImageUrl` tồn tại trên entity/DB nhưng không có trong form/controller (`Create` chỉ bind field gửi lên; view không có input) → field chết/không quản trị từ admin; không vi phạm rule nhưng nên dọn hoặc bổ sung UI nếu cần.
- Không kiểm tra trùng tên danh mục (`Name` không unique trong `AppDbContext`) → có thể tạo 2 category cùng tên; không có yêu cầu rõ, [Unverified/Assumed] có thể chấp nhận.
- Không có `AuditLog` cho Create/Edit/Delete category (BR-ADMIN-07 / `ISSUE-ADMIN-014`).
- `SortOrder` âm được chấp nhận (không `[Range]`), có thể dùng để ưu tiên trước; không ảnh hưởng toàn vẹn.
- Không phân trang/`Index` nạp toàn bộ categories kèm đếm; số nhỏ.

## Linked issues
- Không có issue riêng (rule nhất quán); liên quan audit coverage: [[ISSUE-ADMIN-014_audit-coverage-gaps]]

## Evidence
- `CategoriesController.cs` L9–10, 16–35, 45–80.
- `AppDbContext.cs` khối `Category` và `Product` FK `OnDelete(DeleteBehavior.SetNull)`.
- `Core/Entities/Category.cs`; `Views/Categories/{Index,Create,Edit}.cshtml`.
