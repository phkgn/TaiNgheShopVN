---
id: ISSUE-RMA-006
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: f0aa85d
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/rma
  - issue
  - data-integrity
  - points
---

# ISSUE-RMA-006 — Thu hồi điểm bị "xóa nợ" im lặng khi khách đã tiêu điểm, không có ledger

## Summary
Khi Approve, điểm hoàn trả bị trừ bằng `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke)`. Nếu khách đã tiêu điểm (số dư < `revoke`), phần thiếu bị bỏ qua vĩnh viễn; hệ thống không lưu/căn cứ nào cho thấy đã thu hồi bao nhiêu điểm, không audit points, và `revoke` làm tròn xuống (`(int)` cast), base luôn là `order.PointsEarned` đầy đủ. `MembershipLevel` là computed từ `MembershipPoints` nên không có drift level lưu cứng. [Verified]

## Severity rationale
- **Medium**: sai lệch điểm tích lũy/membership (giảm nhẹ thất thoát ưu đãi tương lai), không có dấu vết để đối soát; nhưng không phải lỗ hổng bypass trực tiếp. Nếu kết hợp [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] thì revoke bị tính lặp trên cùng `order.PointsEarned`.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:89-97` — điều kiện revoke và `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke);`.
- `TaiNgheVN.Core/Pricing/OrderMath.cs:108-114` — `var revoke = (int)(pointsEarned * (double)refund / orderGoodsPaidTotal);` (cắt phần thập phân, dùng `double` thay vì `decimal`), `Math.Min(pointsEarned, revoke)`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:101-102` — audit log chỉ ghi `{ Status, Refund }`, không ghi số điểm đã thu hồi; `ReturnRequest` entity không có field `PointsRevoked` (`ReturnRequest.cs:12-37`).
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:157-164` — điểm chỉ cộng khi Delivered (`buyer.MembershipPoints += order.PointsEarned`), không có ledger giao dịch điểm.
- `TaiNgheVN.Core/Entities/AppUser.cs:19-22` — `MembershipLevel`/`DiscountPercent` computed từ `MembershipPoints` (không có field level riêng → không drift lưu trữ) [Verified — đạt].

## Expected vs Actual
- **Expected**: số điểm thu hồi phản ánh đúng tỷ lệ hoàn (làm tròn nhất quán bằng `decimal`), tổng thu hồi trên một đơn ≤ `PointsEarned`; nếu khách không đủ điểm thì ghi nhận công nợ/âm hoặc chặn/ghi log rõ ràng; lưu ledger + audit.
- **Actual**: `Math.Max(0, ...)` cắt im lặng phần không thu được; không lưu số đã thu hồi; revoke tính lại từ `order.PointsEarned` cho mỗi request; không có audit chi tiết điểm.

## Failure scenario & impact
- Đơn Delivered cộng 50 điểm; khách dùng/tiêu hết 45 điểm, còn 5 điểm.
- Return được duyệt hoàn 100% hàng → `revoke = 50`; code set `MembershipPoints = Max(0, 5 - 50) = 0` → 45 điểm bị xóa nợ.
- Trường hợp khác: 2 request Approved cho cùng đơn (do ISSUE-RMA-001) → revoke tính 50 + 50 dù `PointsEarned = 50` (nếu điểm hiện tại đủ).
- **Impact**: thất thoát giá trị membership; không thể audit/giải trình khi khách hỏi "tại sao mất điểm"; báo cáo điểm không đối soát được.

## Drift dimension
- Edge cases/data integrity (clawback biên, rounding); business logic consistency; architecture/SSOT (không có ledger điểm).

## Recommended fix
1. Lưu ledger biến động điểm (bảng `PointTransactions` hoặc tối thiểu `PointsRevoked` trên `ReturnRequest` + audit field) và trừ theo nguyên tắc không vượt `PointsEarned − đã revoke`.
2. Xử lý thiếu điểm: hoặc cho phép âm có kiểm soát, hoặc ghi công nợ/flag để admin xử lý; không âm thầm `Max(0, ...)`.
3. Tính `revoke` bằng `decimal` với `MidpointRounding` nhất quán; đưa vào unit test cho các tỷ lệ lẻ.
4. Ghi số điểm thu hồi vào AuditLog (`Approve` newValues).

## Verification steps
- Unit test `OrderMath.RevokePoints` cho các tỷ lệ lẻ (ví dụ 50 điểm, refund/paid = 1/3) → assert làm tròn theo quy tắc đã chọn.
- Test Approve với user có `MembershipPoints = 5`, đơn `PointsEarned = 50`, return full → assert có bản ghi/audit phản ánh 45 điểm không thu hồi được (hoặc trạng thái nợ theo thiết kế).
- Test 2 request Approved cùng đơn → tổng điểm trừ ≤ `PointsEarned`.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-007_return-not-synced-order-reports]]

## Fix Verification
- **Status:** fixed (wave 7D) · **fix_commit:** `f0aa85d` · **red_commit:** `ad26948` · **baseline:** `422ea41` (branch `fix/rma-points`, worktree `fix-rma-points`) · **merge HEAD:** `e6d3e97`.
- **Root cause:** Approve dùng `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke)` nên âm thầm bỏ phần clawback không thu được; không có `PointsDebt`/ledger; `RevokePoints` dùng double cast truncation thay vì làm tròn decimal; path Delivered earn không settle debt/ledger.
- **Fix tóm tắt:** thêm `AppUser.PointsDebt` + entity `PointTransaction` (ledger, unique `Reference`, Type string, FK User cascade, OrderId/ReturnRequestId SetNull, indexes); `OrderMath` đổi sang decimal + `MidpointRounding.AwayFromZero` + `SplitEarnedPoints`/`SplitRevokedPoints`; `MembershipPointsService` dùng chung cho Return Approve (thu `min(balance, revoke)`, phần thiếu vào `PointsDebt`, ghi ledger `Return#id:Revoked` trong transaction RMA-001) và Admin Orders Delivered earn (settle `PointsDebt` trước, credit phần còn lại, ghi ledger `Order#id:Earned` trong transaction `UpdateStatus`); idempotent theo `Reference`; migration `20261217165201_AddPointLedgerAndDebt` thêm cột/bảng/index + backfill `Opening:{userId}` cho user có số dư khác 0; Admin Returns Details hiển thị `PointsCollected/PointsDebtAdded`, Profile cảnh báo debt (không mass-bind), Checkout Success note debt; giữ RMA-001 atomic claim/restock idempotency + RMA-002.
- **Files changed (18):** `TaiNgheVN.Core/Entities/AppUser.cs`, `TaiNgheVN.Core/Entities/PointTransaction.cs` (mới), `TaiNgheVN.Core/Pricing/OrderMath.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Infrastructure/Migrations/20261217165201_AddPointLedgerAndDebt.cs` + `.Designer.cs` (mới), `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`, `TaiNgheVN.Web/Services/MembershipPointsService.cs` (mới), `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Areas/Admin/Models/ReturnDetailsViewModel.cs`, `TaiNgheVN.Web/Areas/Admin/Views/Returns/Details.cshtml`, `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Models/ProfileViewModel.cs`, `TaiNgheVN.Web/Views/Account/Profile.cshtml`, `TaiNgheVN.Web/Views/Checkout/Success.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-006_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `ad26948` (chỉ thêm test file) — targeted `AuditFix_RMA006_Tests` → Total 4, **Failed 4** (RevokePoints 16 vs 17; thiếu cột `PointsDebt`; thiếu bảng `PointTransactions`; thiếu hiển thị debt profile/details).
  - Targeted `AuditFix_RMA006` (worktree) → Total 4, Passed 4, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 536, Failed 0, Skipped 0, Total 536; `has-pending-model-changes` EXIT 0; fresh temp DB `MigrateAsync` 2 lần ổn định; test migrate từ `AddPaymentTransactions` với legacy user 123 điểm → Opening row đúng, chạy lại no-op.
  - Integrator wave 7D (seq 400, HEAD `e6d3e97`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 566, Failed: 0, Skipped: 0, Total: 566` (+34 từ wave 7C); 17 migrations coherent (mới `20261217165201_AddPointLedgerAndDebt`); `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 391) · critic-7 PASS (seq 393) · integrator-4 wave 7D PASS (seq 400) · coordinator duyệt (seq 401).
- **Residual (non-blocking):** seed/demo accounts tạo sau migration có `MembershipPoints` khác 0 nhưng không có Opening ledger row (Program/DemoDataSeeder ngoài scope; ledger sum không reconcile cho seed, mutation row vẫn ghi); rounding đổi từ truncation sang `AwayFromZero` (tăng nhẹ clawback phân số; test RMA-001/004 pass); legacy Approved return trước ledger chỉ có `PointsRevoked` không có breakdown collected/debt; chưa có endpoint/listing Admin điều chỉnh `PointsDebt` (chỉ settle khi Delivered earn sau); không guard int overflow cực đoan; prior `PointsRevoked=0` legacy tính lại theo rounding mới (conservative nhẹ); Approve unique-ledger collision vẫn trả lỗi chung "Lỗi khi duyệt" (rollback an toàn); `ISSUE-DB-017` concurrent points lost-update vẫn out of scope; Profile view artifact indent nhỏ trên `@if`; deploy cần apply 6 pending migrations cho Web DB.
