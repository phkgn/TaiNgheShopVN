---
id: BR-ADMIN-10
type: business-rule
severity: Info
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CategoriesController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/CouponsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReportsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Reports/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml
tags:
  - audit/admin
  - audit/business-rule
  - area/authorization
  - security/authorization
---

# BR-ADMIN-10 — Ma trận phân quyền & CSRF của back-office Admin

## Rule statement
- Mọi controller trong `Areas/Admin` phải yêu cầu đăng nhập + role phù hợp (`Admin` hoặc `Admin,Manager`) ở tầng BE; UI chỉ là lớp hỗ trợ.
- Hành động đặc quyền (quản lý user, audit log, banner, export báo cáo, nhập kho/cancel PO/adjust stock, complete return) chỉ `Admin`.
- Mọi POST/PUT/DELETE trong admin phải có `[ValidateAntiForgeryToken]`.
- Nếu UI ẩn nút theo role (ví dụ export Reports), BE phải khớp 403 với role đó (không ẩn mà BE lại cho phép hoặc ngược lại).

## Source of truth
- Attributes controller (grep `^\[Area|^\[Authorize` toàn bộ `Areas/Admin/Controllers/*.cs`):
  - `Admin` only: `AuditLogsController` L9, `BannersController` L12, `UsersController` L12.
  - `Admin,Manager`: `Categories`, `Chat`, `Coupons`, `Dashboard`, `Inventory`, `Orders`, `Products`, `Reports`, `Returns`, `Reviews`, `Subscribers`.
  - Action-level `[Authorize(Roles="Admin")]`: `ReportsController.ExportExcel/ExportPdf` L80/L90; `InventoryController.CompletePO/CancelPO/Adjust` L94/L117/L132; `ReturnsController.Complete` L131 (và `ProductsController`/`Admin Chat` ngoài phạm vi admin-report).
- `Views/Reports/Index.cshtml` L27–42: nút export chỉ render `@if (User.IsInRole("Admin"))`, Manager thấy ghi chú "Chỉ Admin mới xuất được báo cáo."
- Rà soát antiforgery: mọi action `[HttpPost]` trong `Areas/Admin/Controllers/*.cs` đều có `[ValidateAntiForgeryToken]` (script grep cặp `[HttpPost]` + 2 dòng kế, không có ngoại lệ).

## Cross-layer matrix
| Layer | Evidence | Verdict |
|---|---|---|
| UI | `_AdminLayout.cshtml` menu Admin; `Views/Reports/Index.cshtml` L27–42 gate export theo role; `Users/Subscribers/Coupons` views ẩn/hiện nút theo dữ liệu (IsSelf, TimesUsed). | [Verified] Khớp BE. |
| FE | Không có JS bypass; confirm dialog chỉ UX. | [Verified] n/a |
| API | Không có API admin (chỉ `Auth/Locations/Orders/Products` trong `Controllers/Api`); admin là MVC cookie auth. | [Verified] Không có đường API song song thiếu role. |
| BE | Attribute class + action combine AND; antiforgery đầy đủ; `DashboardController.TestNotification` POST có antiforgery + role Admin/Manager. | [Verified] Nhất quán; xem gap endpoint test. |
| DB | Role Identity lưu `AspNetRoles`/`AspNetUserRoles`; seed `Admin/Manager/Customer` (`Program.cs` L549–555). | [Verified] |

## Consistency verdict
[Verified] **Nhất quán** trong phạm vi back-office được kiểm tra:
- Không controller admin nào thiếu `[Authorize]`.
- Reports export: UI ẩn với Manager **và** BE chặn `[Authorize(Roles="Admin")]` — đúng cả hai chiều; Manager vẫn xem `Reports/Index` (class-level `Admin,Manager`).
- `UsersController` và `AuditLogsController` Admin-only, không có UI cho Manager; `BannersController` Admin-only.
- Toàn bộ POST admin có antiforgery; không phát hiện action `[HttpPost]` thiếu token.
- Không có endpoint API admin tương ứng để lọt quyền.

## Gaps/edge cases (không tạo issue trùng)
- `DashboardController.TestNotification` (POST `/Admin/Dashboard/TestNotification`) là endpoint test gửi `NewOrder` giả tới group `"Admins"` vẫn tồn tại ở mọi môi trường, có nút "Gửi thông báo thử" trên Dashboard cho cả `Admin,Manager`. Có antiforgery + role nên rủi ro thấp; worker messaging đã ghi nhận trong `BR-MSG-03_admin-realtime-notifications` → không tạo issue trùng.
- `BannersController` chỉ Admin trong khi `Categories/Coupons` cho Manager — có thể là chủ ý; nếu Manager cần quản lý banner thì là ma trận lệch nghiệp vụ (chưa có yêu cầu rõ, [Unverified/Assumed]).
- `ReportsController.Index` cho Manager xem toàn bộ số liệu tài chính (doanh thu/công nợ/tồn kho) — phân quyền hiện tại có chủ ý (`Admin,Manager`), nhưng cần xác nhận business (Manager có nên xem lợi nhuận/công nợ?).
- SignalR `AdminHub` authorization thuộc phạm vi auth/messaging; ở đây chỉ xác nhận MVC admin.

## Linked issues
- Không có issue riêng trong phạm vi ADMIN (rule này được xác nhận nhất quán).

## Evidence
- Grep attributes 13 controller admin (kết quả ở Source of truth).
- `ReportsController.cs` L11–13, 80, 90; `Views/Reports/Index.cshtml` L27–42.
- `DashboardController.cs` L242–261.
- `Program.cs` L549–555.
