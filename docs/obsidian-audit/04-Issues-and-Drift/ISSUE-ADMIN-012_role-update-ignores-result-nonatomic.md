---
id: ISSUE-ADMIN-012
type: issue
severity: High
status: fixed
fixed_at: 2026-12-17
fixed_commit: c003196
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs
  - TaiNgheVN.Web/Areas/Admin/Models/UserViewModel.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Users/EditRole.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Users/Create.cshtml
tags:
  - audit/admin
  - audit/issue
  - security/authorization
  - drift/cross-layer-contract
  - dimension/data-integrity
---

# ISSUE-ADMIN-012 — Gán/cập nhật role bỏ qua `IdentityResult`, không whitelist role, không nguyên tử

## Summary
`UsersController.Create` nhận `model.Role` từ form và gọi `_userManager.AddToRoleAsync(user, model.Role)` mà **không kiểm tra role tồn tại/whitelist** và **bỏ qua `IdentityResult`**; `EditRole` lấy danh sách `RoleName` do client post, gọi `RemoveFromRolesAsync` rồi `AddToRolesAsync` thành hai bước lưu riêng, cũng **bỏ qua kết quả**, sau đó vẫn `UpdateSecurityStampAsync` và báo thành công. Hậu quả: user được tạo nhưng mồ côi không role (hoặc lỗi 500 sau khi đã lưu user); cập nhật role có thể bị gỡ role cũ nhưng không thêm được role mới, báo "thành công" giả; client có thể chèn `RoleName` tùy ý.

## Severity rationale
**High** — quản lý quyền truy cập (privilege) bị sai lệch/không xác định: user không role, partial role update, thông báo thành công sai, security stamp bị đổi; guard last-admin chỉ tuần tự nên có race; không leo thang trực tiếp (chỉ Admin gọi được) nhưng gây lỗi phân quyền và mất kiểm soát trạng thái tài khoản.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs:12` — `[Authorize(Roles="Admin")]` (chỉ Admin gọi được) [Verified].
- `:126` `CreateAsync(user, ...)` đã lưu user; `:136-139`:
  - `if (!string.IsNullOrEmpty(model.Role)) await _userManager.AddToRoleAsync(user, model.Role);` — không check `model.Role` ∈ role DB/whitelist; không kiểm tra `IdentityResult` [Verified].
- `:178-181` `EditRole` lấy `selectedRoles = model.Roles.Where(IsSelected).Select(RoleName)` — `RoleName` đến từ hidden input/form (`Views/Users/EditRole.cshtml` render hidden `Roles[@i].RoleName`), client sửa được [Verified].
- `:201-203` `await _userManager.RemoveFromRolesAsync(user, rolesToRemove);` — bỏ qua kết quả [Verified].
- `:206-208` `await _userManager.AddToRolesAsync(user, rolesToAdd);` — bỏ qua kết quả; nếu `selectedRoles` chứa role không tồn tại, `UserManager.AddToRolesAsync` trả `IdentityResult.Failed(RoleNotFound)` (không thêm) nhưng controller vẫn tiếp tục [Verified từ hành vi Identity].
- `:211-212` `if (rolesToRemove.Any() || rolesToAdd.Any()) await _userManager.UpdateSecurityStampAsync(user);` — chạy kể cả khi add fail [Verified].
- `:214` luôn `TempData["Success"] = "Đã cập nhật vai trò..."` [Verified].
- `:126-139` nếu `AddToRoleAsync` ném exception với role không tồn tại (UserStore EF `AddToRoleAsync` ném `InvalidOperationException` khi không tìm thấy role — theo implementation Identity EF) → action 500 sau khi `CreateAsync` đã commit user [Unverified/Assumed chi tiết exception; cơ chế lưu trước rồi gán role sau là Verified].
- `:191-198` last-admin check đọc `IsLastAdminAsync` (`:31-35`) trước khi remove — không transaction/khóa [Verified].
- `UserViewModel.cs` — `EditRoleViewModel.Roles` không null-safe/validate; `CreateUserViewModel.Role` `[Required]` nhưng không `[RegularExpression]`/whitelist [Verified].

## Expected vs Actual
- **Expected:** role gửi lên phải được chuẩn hóa và đối chiếu danh sách role hợp lệ trong DB; mọi `IdentityResult` phải kiểm tra, lỗi trả về UI; `Create` không để lại user nếu gán role thất bại; `EditRole` remove+add trong một transaction/compensate; chỉ đổi security stamp và báo thành công khi tất cả thành công; kiểm tra last-admin nguyên tử.
- **Actual:**
  - `Create`: POST `Role=SuperAdmin` → user được tạo (SaveChanges trong CreateAsync), gán role throw/fail, controller bỏ qua (hoặc 500) → user không role; nếu `AddToRoleAsync` trả Failed, controller vẫn Redirect Index + `TempData["Success"]`.
  - `EditRole`: POST `Roles[0].RoleName=Hacker&IsSelected=true` (hoặc role hợp lệ nhưng add fail) → `rolesToRemove` (role cũ) bị remove & lưu, `rolesToAdd` fail → user chỉ còn ít role hơn / mất role cũ; security stamp đổi; UI báo "Đã cập nhật vai trò thành công".
  - Last-admin race: 2 Admin cùng POST hạ quyền Admin cho nhau (hoặc tự hạ người kia) đồng thời: cả hai đọc thấy 2 Admin → cả hai pass guard → cả hai bị remove Admin → 0 Admin.

## Failure scenario & impact
1. Admin tạo tài khoản mới, POST bị sửa `Role=AdminX` → hệ thống 500 (hoặc báo thành công), user tồn tại trong DB nhưng không có role; admin thử tạo lại báo "Email đã được sử dụng".
2. Admin mở `EditRole` cho Manager, request thêm `Roles[3].RoleName=SuperAdmin` + `IsSelected=true`: role Customer/Manager bị gỡ trước (đã lưu), add SuperAdmin fail; UI báo cập nhật thành công; user còn 0 role và bị logout do security stamp.
3. Hai Admin hạ quyền nhau đồng thời → hệ thống không còn Admin, không thể vào `/Admin/Users` để sửa (phải can thiệp DB/seed).

## Drift dimension
Authorization/security role validation + cross-layer contract (hidden form field vs BE) + data integrity/transactions (partial update, race).

## Recommended fix
- Chuẩn hóa/whitelist role: đối chiếu `selectedRoles` với `_roleManager.Roles.Select(r => r.Name)`; nếu có tên lạ → `ModelState.AddModelError` và trả view, không gọi Identity.
- Kiểm tra từng `IdentityResult` (`RemoveFromRolesAsync`, `AddToRolesAsync`, `AddToRoleAsync`) và rollback nếu lỗi; cân nhắc dùng transaction/DB `AspNetUserRoles` trực tiếp hoặc bù trừ khi add fail.
- `Create`: gán role trước/sau trong cùng transaction với tạo user (hoặc xóa user nếu gán role fail); không chuyển hướng thành công khi `IdentityResult` fail.
- Chỉ `UpdateSecurityStampAsync` + báo thành công khi không có lỗi; thêm lock/transaction cho guard last-admin (kiểm tra lại sau khi lưu hoặc dùng `SERIALIZABLE`/unique guard).
- Test: fake `UserManager` trả `IdentityResult.Failed`; POST `RoleName=SuperAdmin`; kỳ vọng lỗi validation, role/user không đổi; test race last-admin (nếu khả thi).

## Verification steps
1. POST Create role `"SuperAdmin"` (không có trong `AspNetRoles`) → HTTP 200 view kèm lỗi, `AspNetUsers` không có row mới.
2. POST Create role `"Customer"` → user + role Customer lưu thành công.
3. POST EditRole chứa thêm `RoleName "Fake"` + `IsSelected=true` → lỗi validation, `AspNetUserRoles` giữ nguyên như trước; security stamp không đổi.
4. Kiểm tra chuỗi hai request đồng thời hạ 2 Admin cuối (viết test/integration) → còn ít nhất 1 Admin.

## Links
- Source rule: [[BR-ADMIN-06_user-role-guardrails]]
- Related: [[ISSUE-ADMIN-014_audit-coverage-gaps]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 1) · **fix commit:** `c003196` · **red commit:** `0ce933d` · **branch:** `fix/admin-role`
- **Files changed (summary):** `TaiNgheVN.Web/Areas/Admin/Controllers/UsersController.cs` (whitelist/canonicalize role từ DB, kiểm tra mọi `IdentityResult`, transaction/compensate, guard last-admin trong mutation gate + serializable transaction), `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-012_Tests.cs` (mới).
- **Commands + raw result:**
  - `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter "FullyQualifiedName~AuditFix_ISSUE_ADMIN_012_Tests"` → Total 11, Passed 11, Failed 0, Skipped 0.
  - `dotnet test TaiNgheVN.sln --logger "console;verbosity=minimal"` (pre-integration) → Failed 0, Passed 238, Skipped 0, Total 238.
  - Integrator wave 1 (seq 117, HEAD `6254b84`): build 0 warn / 0 err, `Failed: 0, Passed: 263, Skipped: 0, Total: 263`.
- **Gate confirmations:** prover-admin PASS (seq 108) · critic-2 PASS (seq 112) · integrator-test wave 1 PASS (seq 117).
- **Aliases resolved:** none.
