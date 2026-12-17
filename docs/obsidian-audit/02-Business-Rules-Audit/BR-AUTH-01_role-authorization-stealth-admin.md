---
id: BR-AUTH-01
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Services/SecurityGuards.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Views/Shared/_Layout.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml
tags:
  - audit/auth
  - audit/auth/rbac
---

# BR-AUTH-01 — Role & area authorization + Stealth Admin 404

## Rule statement
Mọi route quản trị (`/Admin/**`, `/hubs/admin`, `/Products/Create|Edit|Delete*`, `/Orders/Index`) chỉ
được phép cho `Admin`/`Manager`; riêng quản trị người dùng (`/Admin/Users*`), `AuditLogs`, `Reports` export,
`Inventory` mutation và `Returns/Complete` chỉ dành cho `Admin`. Khách vãng lai / Customer / Manager không đủ
quyền phải nhận 404 (không lộ route, không redirect về login). UI chỉ được ẩn nút khi BE thật sự chặn.

## Source of truth
- `TaiNgheVN.Web/Program.cs:505-520` — middleware gọi `SecurityGuards.ShouldStealthHideAs404` trước `UseAuthorization`.
- `TaiNgheVN.Web/Services/SecurityGuards.cs:24-54` — phân loại `isAdmin`/`isStaff`, danh sách path prefix.
- `TaiNgheVN.Web/Program.cs:138-182` — cookie event `OnRedirectToAccessDenied` trả 404 (non-AJAX) / 403 (AJAX).
- `TaiNgheVN.Web/Program.cs:169-181`; `TaiNgheVN.Web/Controllers/AccountController.cs:446-450` — AccessDenied cũng 404.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `_Layout.cshtml:111-117` ẩn link "Quản trị" theo role; `_AdminLayout.cshtml:102-113` ẩn menu Users/AuditLogs với Manager; `Products/Details.cshtml:341-346` ẩn nút Sửa; `Reports/Index.cshtml:29-37,51-54`; `Inventory/Index.cshtml:45`; `Inventory/PurchaseOrders.cshtml:91` ẩn nút Admin-only | [Verified] khớp BE phần lớn; ngoại lệ duy nhất: nút Complete ở `Returns/Details.cshtml:197-200` hiện cho cả Manager trong khi BE chỉ cho Admin — đã được worker RMA ghi nhận tại `04-Issues-and-Drift/ISSUE-RMA-005_manager-complete-role-mismatch.md` (không tạo trùng) |
| FE | Không có quyết định phân quyền trong `wwwroot/js/*`; JS chỉ render dữ liệu server đã lọc | [Verified] ổn |
| API | `OrdersApiController.cs:10-12` `[Authorize(AuthenticationSchemes="Bearer")]`; `ProductsApiController.cs`, `LocationsApiController.cs`, `SuggestController.cs` public có chủ đích; không có API admin | [Verified] không lộ endpoint admin qua API |
| BE | `[Authorize(Roles="Admin,Manager")]` trên toàn bộ Admin controllers (grep `Areas/Admin/Controllers/*.cs`); action-level `[Authorize(Roles="Admin")]` tại `UsersController.cs:12`, `ReportsController.cs:80,90`, `InventoryController.cs:94,117,132`, `ReturnsController.cs:131`; `OrdersController.cs:18`; `ProductsController.cs:172,204,257,271,488,498,655`; `ChatHub.cs:11`, `AdminHub.cs:10` | [Verified] đúng, `[Authorize]` class + action kết hợp AND |
| DB | Vai trò seed cố định `Admin`, `Manager`, `Customer` (`Program.cs:550`); role lưu Identity `AspNetRoles` | [Verified] ổn |

## Consistency verdict
**Tạm ổn.** Thứ tự pipeline đúng: `UseAuthentication` (503) → stealth middleware (507) → `UseAuthorization` (522).
Không lộ route admin cho khách (test `SecurityAuditTests.cs:42-83`). Duy nhất 1 drift UI/BE ở nút Complete
(Manager thấy nút nhưng bị 404), đã ghi nhận ở khu vực RMA (`ISSUE-RMA-005`), không lặp issue AUTH.

## Gaps / edge cases
- [Verified] `EmailConfirmed`/manager role mới thêm sau này không tự có stealth prefix — nếu thêm role mới (vd "Support")
  phải cập nhật `SecurityGuards.cs` vì `/Admin/**` hard-code `isStaff = Admin|Manager` (`SecurityGuards.cs:27-28,35-43`).
- [Verified] `ShouldStealthHideAs404` chỉ che prefix cố định; admin action tương lai đặt ngoài các prefix này sẽ rơi về
  403/404 của cookie event (vẫn an toàn, nhưng khác hành vi stealth).
- [Unverified/Assumed] Không có test integration cho `/hubs/admin` negotiate thực tế; chỉ có unit test `ShouldStealthHideAs404`.

## Linked issues
- Không có issue AUTH riêng; drift nút Complete do Manager thấy thuộc `ISSUE-RMA-005`.

## Evidence
- `Program.cs:505-520`, `Program.cs:138-182`, `SecurityGuards.cs:24-54`, `ReturnsController.cs:130-141`, `Returns/Details.cshtml:187-203`, `_AdminLayout.cshtml:102-113`, `Reports/Index.cshtml:29-37`.
