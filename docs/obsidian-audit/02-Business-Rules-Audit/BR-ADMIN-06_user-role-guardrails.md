---
id: BR-ADMIN-06
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Areas/Admin/Models/UserViewModel.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Users/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Users/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Users/EditRole.cshtml
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/admin
  - audit/business-rule
  - area/users
  - security/authorization
---

# BR-ADMIN-06 — Ràng buộc quản trị tài khoản & phân quyền

## Rule statement
Chỉ `Admin` được quản lý người dùng (`UsersController`). Mọi thao tác phải bảo toàn các bất biến:
- Không tự xóa/khóa/tự bỏ quyền `Admin` của chính mình.
- Hệ thống luôn còn ít nhất 1 tài khoản `Admin`.
- Chỉ gán các role tồn tại trong DB (`Admin`, `Manager`, `Customer`); role do client gửi phải được kiểm tra và mọi `IdentityResult` phải được xử lý; cập nhật role phải nguyên tử (remove + add) và thu hồi session cũ (`UpdateSecurityStamp`).
- Khóa tài khoản phải vô hiệu hóa phiên hiện tại; mở khóa phải hoạt động lại được.
- Xóa tài khoản không được phá vỡ dữ liệu đơn hàng (Orders SetNull) hay để lại dữ liệu mồ côi.

## Source of truth
- `UsersController` (`[Authorize(Roles="Admin")]` L11–12): `Index` L38–87, `Create` L99–143, `EditRole` L172–216, `ToggleLock` L221–262, `Delete` L267–300, helpers `CurrentUserId`, `IsLastAdminAsync` L31–34.
- `Program.cs` role seed L549–555; admin seed L574–598.
- `AppDbContext` relationships: `Order.User` SetNull; Review/Wishlist/Cart/UserAddress/ReturnRequest.User cascade.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Users/Index.cshtml` L~114–140 | Ẩn nút khóa/xóa cho `IsSelf`; hiện "Bạn". Nút EditRole vẫn hiện cho self (BE chặn bỏ Admin self). `Create.cshtml` select Role lấy từ `ViewBag.Roles`. `EditRole.cshtml` render checkbox + hidden `RoleName` có thể bị sửa. |
| FE | HTML confirm cho khóa/xóa; không validate role list | Client-side only. |
| API | Không có API quản trị user | n/a |
| BE | `Create` L126 CreateAsync; L136–139 `AddToRoleAsync` **không kiểm tra Role hợp lệ**, bỏ qua `IdentityResult`. `EditRole` L178–181 lấy `RoleName` client; L201–208 `RemoveFromRolesAsync` rồi `AddToRolesAsync` tách 2 lần lưu, **bỏ qua IdentityResult**; L211–212 luôn update security stamp. `ToggleLock` L255–257 set LockoutEnd +100 năm + security stamp. `Delete` L280–285 chặn last admin; L291 `DeleteAsync`. | Guard tự bảo vệ & last-admin có cho luồng tuần tự; thiếu whitelist role, thiếu kiểm tra kết quả, không nguyên tử. |
| DB | `AppDbContext` Identity tables | Không CHECK role value; quan hệ cascade/SetNull như comment L287–288. |

## Consistency verdict
- **[Verified] Nhất quán:** `[Authorize(Roles="Admin")]` trên controller (L12) khớp với việc UI chỉ là Admin (menu `_AdminLayout` chỉ vào Users? — được bảo vệ bởi controller); CSRF token có trên mọi POST. Guard self (L184, L227, L273) và last-admin (L191–198, L237–244, L281–285) hoạt động đúng cho request tuần tự; khóa/mở khóa + security stamp đúng (`UpdateSecurityStampAsync` L257).
- **[Verified] Lỗ hổng nghiêm trọng:** gán/cập nhật role không kiểm tra role tồn tại và bỏ qua `IdentityResult`, remove/add không nguyên tử → tạo user mồ côi không role (Create) hoặc cập nhật nửa vời + báo thành công giả (EditRole) → [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]].
- **[Verified] Race last-admin:** `IsLastAdminAsync` đọc danh sách Admin rồi mới remove/lock/delete; hai request đồng thời có thể cùng qua guard (đặc biệt khi có ≥2 Admin và 2 request hạ quyền/xóa khác nhau) — không transaction/serialization. Ghi nhận trong Gaps (khó tái hiện, SQLite serialize ghi nhưng đọc–kiểm–ghi không khóa).
- **[Verified] Không có audit log** cho Create/EditRole/ToggleLock/Delete → thuộc [[ISSUE-ADMIN-014_audit-coverage-gaps]] (BR-ADMIN-07).
- **[Verified] N+1:** `Index` L62–64 gọi `GetRolesAsync(user)` trong vòng lặp từng user (10 user = 10 query role) — chấp nhận được ở page 10 nhưng là N+1; ghi trong Gaps.
- **[Verified] Search** L44–47: `Email!.ToLower().Contains` + `FullName.ToLower().Contains`; SQLite `lower()` chỉ ASCII nên ký tự hoa tiếng Việt (Đ/Á/…) không được lower hóa — tìm kiếm có thể trượt với tên viết hoa có dấu; ghi trong Gaps.

## Gaps/edge cases
- `Create` không gán role mặc định nếu `model.Role` rỗng (annotation `[Required]` chặn ở model, nhưng nếu post rỗng lỗi model). Nếu `AddToRoleAsync` fail sau khi user đã lưu → user tồn tại không role, không rollback.
- `EditRole` có thể post `Roles = null`? `EditRoleViewModel.Roles` khởi tạo list; model binder có thể set null nếu post thiếu → L178 `model.Roles.Where` ném `NullReferenceException` → 500. `Roles` không có `[Required]`/kiểm tra null.
- `EditRole` không check `model.UserId` rỗng; `FindByIdAsync` trả null → NotFound.
- `ToggleLock` mở khóa không reset `AccessFailedCount` (không đáng kể); `LockoutEnd = UtcNow.AddYears(100)` (giá trị gần max DateTimeOffset nhưng hợp lệ).
- `Delete` không chặn xóa Manager/Customer đang có đơn; đơn chuyển guest (`UserId=null`) đúng thiết kế SetNull, nhưng mất liên kết lịch sử khách (điểm membership, địa chỉ, giỏ hàng bị cascade xóa) — không có soft delete/audit.
- Seed admin chỉ tạo ngoài Development khi có `Seed:AdminPassword` (`Program.cs` L574–598); không liên quan bug nhưng là precondition của "last admin".

## Linked issues
- [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]]

## Evidence
- `UsersController.cs` L31–34, 62–64, 126–139, 178–212, 227–259, 273–299.
- `Views/Users/Index.cshtml` L~114–146; `EditRole.cshtml`; `Create.cshtml`.
- `UserViewModel.cs` `EditRoleViewModel`.
- `Program.cs` L549–598; `AppDbContext.cs` quan hệ Order/Review/Wishlist/UserAddress/ReturnRequest.
