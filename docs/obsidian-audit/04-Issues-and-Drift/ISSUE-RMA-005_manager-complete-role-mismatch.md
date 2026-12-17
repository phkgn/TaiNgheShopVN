---
id: ISSUE-RMA-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 7a6cf91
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

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `7a6cf91` · **red_commit:** `9ff4072` · **baseline:** `a1c3bd6` (branch `fix/rma-manager`, worktree `fix-rma-manager`) · **merge HEAD:** `422ea41`.
- **Root cause:** view `Details.cshtml` render nút/form Complete cho cả Manager trong khi action `Complete` chỉ có `[Authorize(Roles="Admin")]` → Manager thấy nút nhưng POST bị 403; quyền không có SSOT chung giữa controller/view.
- **Fix tóm tắt:** thêm `ReturnRolePolicy` (Web/Services) làm SSOT: `StaffRoles="Admin,Manager"` (class controller), `CompleteRoles="Admin"` (action Complete), `CanComplete(ClaimsPrincipal)=IsInRole("Admin")`; `DetailsController` set `CanComplete` server-side trên `ReturnDetailsViewModel`; view chỉ render form Complete (giữ `HttpPost` + antiforgery) khi `Model.CanComplete`, Manager thấy note "Chỉ Admin mới đánh dấu hoàn tất được."; không đổi quyền Approve/Reject/Complete hiệu lực, không nới quyền.
- **Files changed (5):** `TaiNgheVN.Web/Services/ReturnRolePolicy.cs` (mới), `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Areas/Admin/Models/ReturnDetailsViewModel.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-005_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `9ff4072` (chỉ thêm test file) — red rerun độc lập (export `9ff4072`) → **2 failed / 3 passed** (VM baseline thiếu `CanComplete`; view render Complete form cho mọi staff); HEAD → 5/5 pass.
  - Targeted `AuditFix_RMA005` (class `AuditFix_RMA005_Tests`; filter `AuditFix_ISSUE_RMA_005` không match) → Total 5, Passed 5, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 510, Failed 0, Skipped 0, Total 510.
  - Integrator wave 7C PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532`; 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 333) · critic-8 PASS (seq 339) · integrator-4 wave 7C PASS (seq 364) · coordinator duyệt (seq 366).
- **Residual (non-blocking):** chưa có test full HTTP pipeline `[Authorize]` 403 (dùng real `AuthorizationPolicy.CombineAsync` + `IAuthorizationService` trên attribute thực tế + direct controller); view gating test bằng source-text + build-time Razor compile, không render runtime; test `Complete_AsAdmin` gọi controller trực tiếp với Admin claims (Manager denial cover bởi policy test); `ReturnRolePolicy` nằm ở Web/Services-local (chưa ở Core; chỉ controller + view dùng); câu intro "Đã duyệt... đánh dấu hoàn tất" vẫn render phía trên note cho Manager (cosmetic).
