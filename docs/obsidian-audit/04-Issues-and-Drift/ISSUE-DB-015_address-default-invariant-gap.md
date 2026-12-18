---
id: ISSUE-DB-015
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 4fb1a68
source_files:
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Addresses/Edit.cshtml
tags:
  - audit/db
  - db/integrity
  - db/address
---

# ISSUE-DB-015 — Invariant "một địa chỉ mặc định/user" không được DB bảo vệ; Edit không thể bỏ mặc định

## Summary
Không có unique filtered index hay transaction khóa cho `UserAddresses.IsDefault` theo `UserId`; logic set/unset nằm rải rác ở Create/Edit/SetDefault/Delete và chạy bằng đọc-rồi-ghi. Concurrent request có thể tạo 2 default hoặc 0 default. Ngoài ra `Edit` chỉ xử lý `addr.IsDefault && !existing.IsDefault`, nên uncheck "Đặt làm địa chỉ mặc định" không có tác dụng.

## Severity rationale
Medium: sai địa chỉ mặc định/checkout autofill; 2 default gây chọn không xác định (`OrderByDescending(IsDefault)` + `FirstOrDefault`); 0 default làm checkout không autofill dù có sổ địa chỉ. Hiện live DB chưa có vi phạm (0 user >1 default) nên chưa gây lỗi dữ liệu đang chạy.

## Evidence
- `AppDbContext.cs:294-302`: `UserAddress` chỉ `HasIndex(a => a.UserId)` (không unique, không filtered `IsDefault`); snapshot `:1261-1309` tương tự — [Verified].
- `AddressesController.cs:34-60` Create: đọc `hasAny` (`:50`), nếu `IsDefault` thì đọc `others` rồi set false từng entity (`:53-57`); SaveChanges `:59` — check-then-act, không transaction/isolation — [Verified].
- `AddressesController.cs:73-95` Edit: `:86` `if (addr.IsDefault && !existing.IsDefault)` → chỉ set true, không có nhánh set false khi `!addr.IsDefault` — [Verified].
- `Views/Addresses/Edit.cshtml`: checkbox `<input asp-for="IsDefault" ...>` label "Đặt làm địa chỉ mặc định" — user uncheck nhưng BE bỏ qua — [Verified].
- `AddressesController.cs:98-106` SetDefault đọc all rồi set `a.IsDefault = a.Id == id`; `:111-123` Delete đọc `wasDefault`, xóa, rồi chọn `FirstOrDefault` (không OrderBy) làm default — [Verified].
- Live DB query: `SELECT UserId, COUNT(*) FROM UserAddresses WHERE IsDefault=1 GROUP BY UserId HAVING COUNT(*)>1` → 0 dòng — [Verified].

## Expected vs Actual
- Expected: DB/transaction đảm bảo tối đa 1 default/user (và ≥1 nếu có địa chỉ); Edit cho phép bỏ default (nếu còn địa chỉ khác thì chọn default mới hoặc chặn rõ ràng).
- Actual: không constraint; race tạo 2 default hoặc xóa default đồng thời để 0 default; uncheck checkbox bị bỏ qua im lặng.

## Failure scenario & impact
1) User mở 2 tab, cả 2 bấm "Thêm địa chỉ" với "mặc định" hoặc SetDefault 2 địa chỉ khác nhau đồng thời: cả hai đọc cùng danh sách `others`, ghi đè; kết quả có thể 2 default. `CheckoutController.Index` lấy `def = addresses.FirstOrDefault(a => a.IsDefault)` sau `OrderByDescending(IsDefault)` → không deterministic địa chỉ giao.
2) User bỏ tick "mặc định" ở địa chỉ đang default rồi Lưu → UI hiển thị vẫn mặc định, gây khó hiểu.

## Drift dimension
Edge cases/data integrity (race, invariant) + Cross-layer contract (UI checkbox vs BE).

## Recommended fix
- Thêm unique filtered index (SQLite hỗ trợ partial index) `CREATE UNIQUE INDEX ... ON UserAddresses(UserId) WHERE IsDefault = 1`; hoặc transaction ngắn + UPDATE atomic (`UPDATE UserAddresses SET IsDefault = CASE WHEN Id=@id THEN 1 ELSE 0 END WHERE UserId=@uid`).
- Sửa `Edit`: nếu `!addr.IsDefault && existing.IsDefault` → tìm default khác hoặc set `existing.IsDefault = false` (và nếu là địa chỉ duy nhất, ép true/không cho bỏ).
- Sửa Delete: chọn default mới deterministic (`OrderBy(Id)`), thực hiện trong cùng transaction.

## Verification steps
1. Test 2 request SetDefault đồng thời (SQLite file 2 connections) → luôn đúng 1 default.
2. Test Edit bỏ tick default trên địa chỉ đang default (khi có địa chỉ khác) → DB còn đúng 1 default và UI phản ánh đúng.
3. Test xóa địa chỉ default → địa chỉ còn lại (nếu có) thành default, không có trường hợp 0 default khi vẫn còn địa chỉ.

## Links
- Source rule: [[BR-DB-10_app-vs-db-constraint-enforcement]]
- Liên quan: —

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `4fb1a68` (rework; prior `966a918`) · **red_commit:** `fe4cda3` + rework `a2d4cd2` · **baseline:** `04abf31` (branch `fix/address-default-db`) · **integrator HEAD:** `92e854a`.
- **Root cause:** invariant "mỗi user có tối đa 1 địa chỉ mặc định" chỉ enforce ở controller logic không có ràng buộc DB; các path (đặt mặc định, xóa địa chỉ mặc định, Checkout SaveAddress, seed/legacy data) có thể để 0 hoặc nhiều default; thiếu unique filtered index + cleanup dữ liệu cũ.
- **Fix tóm tắt:** thêm migration `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`: cleanup dữ liệu (giữ 1 default/user, chuẩn hóa) + filtered unique index `UserId WHERE IsDefault = 1`; controller đảm bảo invariant (set default mới unset default cũ trong transaction; xóa default → chọn default mới nếu còn địa chỉ; chặn bỏ tick default duy nhất với validation error — rework hiển thị lỗi `IsDefault` dưới field `Edit.cshtml` bằng `<span asp-validation-for="IsDefault">` vì summary là `ModelOnly`, và trả `addr.IsDefault=true` khi re-render); `Checkout SaveAddress` cũng unset default cũ đúng; seed/legacy dữ liệu chuẩn hóa.
- **Files changed (8):** `AppDbContext.cs` (filtered unique index config), migration `20261218103223_AddUserAddressDefaultFilteredUniqueIndex.cs` + `.Designer.cs` (mới), `AppDbContextModelSnapshot.cs`, `Areas/Admin`/`Web` controllers liên quan (`AddressesController.cs`, `CheckoutController.cs`), `Views/Addresses/Edit.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_DB-015_Tests.cs` (mới).
- **Reject → rework (đã đóng):** critic-7 REJECT seq 683: `Edit.cshtml` dùng `asp-validation-summary="ModelOnly"` nên lỗi keyed `IsDefault` không hiển thị, và re-render trả checkbox `IsDefault=false` (lệch state DB) khi user bỏ tick default duy nhất. Rework red `a2d4cd2` / fix `4fb1a68`: thêm span `asp-validation-for="IsDefault"` + controller set `addr.IsDefault=true` trước `AddModelError` + thêm test trực tiếp Checkout `SaveAddress=true`; prover-med-c recheck PASS seq 700; critic-8 recheck PASS seq 706.
- **Commands + raw result:**
  - Red `fe4cda3` (chỉ thêm test file); rework red `a2d4cd2` → targeted 12 passed / 1 failed (test sole-address fail trên `IsDefault=true` + span/keyed error); HEAD → 15/15 pass.
  - Targeted `AuditFix_ISSUE_DB_015` (worktree, real SQLite `MigrateAsync`) → Total 15, Passed 15, Failed 0, Skipped 0; Address/Checkout/DB → 87/87 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 938, Failed 0, Skipped 0, Total 938.
  - Migration `has-pending-model-changes` EXIT 0; integrator batch wave 15-16 (seq 723, HEAD `92e854a`): 22 migrations coherent incl `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`; fresh temp DB migrate 22/22, migrate2 no-op, downgrade tới `20261218092059_AddVariantForeignKeys` EXIT 0 (gỡ filtered index), re-up EXIT 0; `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS recheck (seq 700; sau critic reject seq 683 → rework `4fb1a68`) · critic-8 PASS recheck (seq 706) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Alias resolved:** [[ISSUE-CART-008_address-default-invariant-incomplete]] (cùng fix `4fb1a68`).
- **Residual (non-blocking):** filtered unique index là SQLite-specific syntax (project SQLite-only; provider khác cần biến thể); migration cleanup chọn 1 default/user (logic chọn default cũ/Id nhỏ nhất — cần biết khi nâng cấp DB có nhiều default); controller guard vẫn cần thiết (DB index fail sẽ ném `DbUpdateException` nếu bypass controller); Checkout/Profile UI test source/controller, không browser; `Admin` quản lý địa chỉ user khác giữ ownership như cũ.
