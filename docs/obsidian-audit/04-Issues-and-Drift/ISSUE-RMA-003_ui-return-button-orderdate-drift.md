---
id: ISSUE-RMA-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 30f46aa
source_files:
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/rma
  - issue
  - contract-drift
---

# ISSUE-RMA-003 — Nút "Yêu cầu đổi trả" dùng OrderDate, BE dùng mốc log Delivered

## Summary
FE chỉ hiện nút đổi trả khi `(UtcNow - OrderDate) <= 7 ngày`, trong khi BE (`CheckEligible`) tính cửa sổ 7 ngày từ thời điểm log `Delivered` mới nhất (fallback `OrderDate`). Hai lớp dùng hai mốc thời gian khác nhau → đơn đặt > 7 ngày nhưng mới giao ≤ 7 ngày bị FE ẩn nút dù BE cho phép.

## Severity rationale
- **Medium**: chặn quyền lợi khách qua UI (không phải bypass bảo mật; BE vẫn guard đúng). Khách phải tự biết URL hoặc liên hệ shop; tăng khiếu nại. Không Critical vì không gây mất tiền/sai dữ liệu.

## Evidence
- `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml:247-252` — `@if (Model.Status == OrderStatus.Delivered && (DateTime.UtcNow - Model.OrderDate).TotalDays <= 7)` mới render link `Returns/Create`.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:117-125` — `GetDeliveredAtAsync` lấy `OrderLog` mới nhất có `NewStatus == OrderStatus.Delivered`, fallback `order.OrderDate`, chuẩn hóa `.AsUtc()`.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:127-136` — `CheckEligible`: `start = (deliveredAtUtc ?? order.OrderDate).AsUtc(); if ((DateTime.UtcNow - start).TotalDays > 7) ...`.
- `TaiNgheVN.Web/Views/Returns/Index.cshtml:54` — text hướng dẫn "Đơn đã giao trong 7 ngày..." (đúng theo BE, mâu thuẫn với gate FE).
- `TaiNgheVN.Core/Utils/DateTimeExtensions.cs:9-14` — `AsUtc()` với Kind Unspecified gán UTC (SQLite materialize); OrderDate lưu UTC (`Order.cs:9`), log Timestamp UTC (`OrderLog.cs:17`). [Verified]

## Expected vs Actual
- **Expected**: judgment cửa sổ 7 ngày ở FE và BE dùng cùng một nguồn sự thật (deliveredAt từ OrderLog, fallback OrderDate), hoặc FE chỉ dùng BE-provided eligibility.
- **Actual**: FE dùng `OrderDate`; BE dùng `deliveredAt`. Do `deliveredAt ≥ OrderDate`, FE chỉ có thể **ẩn oan** các trường hợp hợp lệ (không mở lỗ hổng).

## Failure scenario & impact
1. Khách đặt hàng ngày 1/12, giao ngày 8/12 (7 ngày vận chuyển).
2. Ngày 10/12 khách vào OrderDetails: `UtcNow - OrderDate = 9 ngày > 7` → nút đổi trả biến mất.
3. Khách vẫn đủ điều kiện theo BE (`UtcNow - deliveredAt = 2 ngày`), gọi trực tiếp `/Returns/Create?orderId=` vẫn tạo được → UX không nhất quán, mất cơ hội gửi yêu cầu.
- **Impact**: giảm tỉ lệ khách gửi return trong cửa sổ hợp lệ; khiếu nại "shop nói 7 ngày mà không cho bấm".

## Drift dimension
- Cross-layer contract/validation drift (UI vs BE); business logic consistency (SSOT thời điểm giao hàng).

## Recommended fix
- Tạo helper dùng chung (ví dụ `ReturnEligibility.Evaluate(order, deliveredAt)`) hoặc truy vấn `GetDeliveredAtAsync` trong `AccountController.OrderDetails`/ViewModel để view dùng cùng `IsReturnEligible` + `ReturnDeadlineUtc`.
- FE hiển thị thêm hạn cuối (`deliveredAt + 7 ngày`) và ẩn nút khi đã hết hạn hoặc khi không còn SL khả dụng.
- Cân nhắc đưa điều kiện này vào một query/service SSOT mà cả `ReturnsController.CheckEligible` và view gọi chung.

## Verification steps
- Seed đơn `OrderStatus=Delivered`, `OrderDate = UtcNow - 9 ngày`, `OrderLog` Delivered `Timestamp = UtcNow - 2 ngày` → mở OrderDetails: nút "Yêu cầu đổi trả" phải hiển thị; GET/POST Create thành công.
- Seed đơn Delivered có log Delivered `UtcNow - 8 ngày` → nút ẩn; POST trực tiếp bị redirect với TempData Error.

## Links
- Source flow: [[FLOW-RMA-01_return-request-creation]]
- Related: [[FLOW-RMA-02_admin-return-processing]]

## Fix Verification
- **Status:** fixed (wave 7B) · **fix_commit:** `30f46aa` · **red_commit:** `a93ddcd` · **baseline:** `b3b2261` (branch `fix/rma-return-ui`, worktree `fix-rma-return-ui`) · **merge HEAD:** `a1c3bd6`.
- **Root cause:** `OrderDetails.cshtml` tính eligibility từ `(UtcNow - Model.OrderDate).TotalDays <= 7` trong khi `ReturnsController` dùng timestamp `OrderLog` Delivered mới nhất (fallback `OrderDate.AsUtc()`); UI/BE có hai nguồn ngày khác nhau nên đơn đặt >7 ngày nhưng giao ≤7 ngày bị ẩn nút dù BE cho phép.
- **Fix tóm tắt:** thêm `ReturnEligibility` (Core) làm SSOT cho cửa sổ 7 ngày UTC + fallback Delivered-log (`ineligible iff now > deliveredAt+7d`, giữ biên đúng 7 ngày eligible); thêm `ReturnEligibilityService` (Web) query Delivered log mới nhất và normalize `AsUtc`; `AccountController.OrderDetails` set `ViewData["ReturnEligibility"]`; `ReturnsController` GET/POST Create dùng cùng service, xóa `GetDeliveredAtAsync`/`CheckEligible` trùng; `OrderDetails.cshtml` gate theo `returnEligibility.IsEligible` (null-safe fail-closed) và hiển thị deadline local; không đổi auth/ownership/antiforgery.
- **Files changed (6):** `TaiNgheVN.Core/Entities/ReturnEligibility.cs` (mới), `TaiNgheVN.Web/Services/ReturnEligibilityService.cs` (mới), `TaiNgheVN.Web/Controllers/AccountController.cs` (+1 dòng `OrderDetails`), `TaiNgheVN.Web/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-003_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `a93ddcd` (chỉ thêm 5 red tests) — targeted `AuditFix_RMA003_Tests` → Total 5, Passed 0, **Failed 5** (`ViewData ReturnEligibility` Assert.NotNull null; view `Assert.DoesNotContain` còn `(DateTime.UtcNow - Model.OrderDate).TotalDays`); red rerun độc lập (export `a93ddcd`) → 5 failed / 0 passed.
  - Targeted (worktree) → Total 9, Passed 9, Failed 0, Skipped 0 (fix commit append thêm 4 helper unit tests; 5 red tests giữ nguyên byte-identical).
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 467, Failed 0, Skipped 0, Total 467 (+9 từ 458); `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7B (seq 312, HEAD `a1c3bd6`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 505, Failed: 0, Skipped: 0, Total: 505`; 15 migrations coherent; `has-pending-model-changes` EXIT 0.
- **Gate confirmations:** prover-med-c PASS (seq 299) · critic-8 PASS (seq 304) · integrator-4 wave 7B PASS (seq 312) · coordinator duyệt (seq 313).
- **Residual (non-blocking):** chưa ẩn nút theo remaining-qty ([[ISSUE-RMA-008_form-prior-qty-silent-clamp]] vẫn open); `EvaluateAsync` query `OrderLogs` cả với đơn chưa Delivered (thêm query nhỏ, semantics không đổi); POST `Returns/Create` eligibility được verify tĩnh là gọi cùng service (test mới gọi trực tiếp GET + helper), assertion view là source-text không render Razor HTTP; deadline hiển thị server-local qua `ToLocalFromUtc` theo convention hiện hữu.
