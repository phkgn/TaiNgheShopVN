---
id: ISSUE-RMA-005
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/rma
  - issue
  - authorization
  - contract-drift
---

# ISSUE-RMA-005 — Manager thấy nút "Đánh dấu hoàn tất" nhưng action Complete chỉ cho Admin

## Summary
`ReturnsController` (Admin area) cho phép cả `Admin,Manager` ở class-level, nhưng action `Complete` có thêm `[Authorize(Roles = "Admin")]`. View `Details.cshtml` render form Complete chỉ dựa trên `Model.Status == Approved`, không kiểm tra role → Manager thấy nút, bấm sẽ bị 403/AccessDenied; quy trình duyệt (Manager được phép) và đóng yêu cầu (chỉ Admin) không nhất quán.

## Severity rationale
- **Medium**: lỗi phân quyền/contract giữa UI và BE gây dead-end vận hành (Manager duyệt xong không thể hoàn tất), không phải bypass bảo mật (BE vẫn chặn đúng). Có thể làm request Approved bị treo nếu không có Admin.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:12-13` — `[Area("Admin")] [Authorize(Roles = "Admin,Manager")]` (class-level).
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:130-132` — `[HttpPost, ValidateAntiForgeryToken] [Authorize(Roles = "Admin")] public async Task<IActionResult> Complete(int id)` (action-level ghi đè class-level).
- `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml:187-203` — `@if (Model.Status == ReturnStatus.Approved)` render form `asp-action="Complete"` cho mọi user vào được trang; không có `User.IsInRole("Admin")`.
- `TaiNgheVN.Web/Program.cs:550` — `string[] roles = { "Admin", "Manager", "Customer" };` (role Manager tồn tại và được dùng cho staff: `Services/SecurityGuards.cs:28`, `Hubs/ChatHub.cs:18`).
- Approve (hoàn tiền + nhập kho + trừ điểm) lại cho phép Manager (`:13,58-59`) → cùng một request Manager làm được bước tài chính nhưng không đóng được.

## Expected vs Actual
- **Expected**: ma trận quyền nhất quán và UI phản ánh đúng role (ẩn nút nếu không đủ quyền), hoặc Complete cũng cho Manager nếu nghiệp vụ cho phép.
- **Actual**: Manager thấy nút Complete → POST bị 403 (AccessDenied) hoặc redirect login-access-denied; yêu cầu vẫn treo ở `Approved`.

## Failure scenario & impact
- Manager đăng nhập, duyệt Approve thành công, thấy nút "Đánh dấu hoàn tất" trên trang Details, bấm → 403.
- **Impact**: dead-end vận hành, phải nhờ Admin; nhầm lẫn trạng thái yêu cầu; nếu shop chỉ có Manager thì không bao giờ Complete được (reports/flow không đóng).

## Drift dimension
- Authorization/security bypass (role contract UI vs BE); cross-layer validation drift.

## Recommended fix
- Chốt ma trận quyền RMA trong một chỗ (policy/constant): ví dụ `Admin,Manager` cho Approve/Reject/Complete (nếu Manager được phép hoàn tất), hoặc giữ Admin-only cho Complete và ẩn form trong `Details.cshtml` khi `!User.IsInRole("Admin")` + ghi chú "Chỉ Admin".
- Nếu giữ giới hạn Admin cho Complete, cân nhắc cả Approve (bước tiền) để tránh lệch quyền tài chính.

## Verification steps
- Đăng nhập bằng user có role `Manager` (seed tạm trong test) → mở `/Admin/Returns/Details/{id}` ở trạng thái Approved: nếu Complete là Admin-only, nút không được render; POST trực tiếp `/Admin/Returns/Complete/{id}` trả 403 và trạng thái không đổi.
- Test role Admin: thấy nút và Complete thành công (`Approved → Completed`).

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]]
