---
id: ISSUE-ORDER-005
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 51034da
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
tags:
  - audit/order
  - audit/issue
  - dimension/architecture
  - dimension/ssot
---

# ISSUE-ORDER-005 — State machine & trạng thái đơn bị lặp ở controller và 2 view (không có SSOT)

## Summary
Bản đồ transition `OrderStatus` tồn tại 2 nơi: `Areas.Admin.OrdersController.IsValidTransition` (`292-305`) và switch hardcode trong `Areas/Admin/Views/Orders/Details.cshtml:6-24` (chỉ để render nút). Thêm nữa, view khách `Views/Account/OrderDetails.cshtml:8-24` lặp lại danh sách bước + label tiếng Việt, lặp với `GetStatusName` (`OrdersController.cs:307-316`). Hiện tại 3 nơi khớp nhau, nhưng khi thêm trạng thái (ví dụ `Refunded` cho luồng RMA) rất dễ lệch: nút hiện transition BE từ chối hoặc ngược lại, timeline khách sai.

## Severity rationale
Low: hiện không gây lỗi runtime (đã đối chiếu 3 nơi khớp), là nợ kiến trúc/SSOT làm tăng rủi ro drift khi mở rộng state machine (liên quan trực tiếp nhu cầu thêm trạng thái Refunded của luồng RMA).

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:292-305` — transition map chuẩn trong `IsValidTransition`: Pending→Confirmed/Cancelled; Confirmed→Processing/Cancelled; Processing→Shipped/Cancelled; Shipped→Delivered.
- `TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml:6-24` — `switch (Model.Status)` dựng `nextStatuses` bằng tay trùng khớp từng nhánh với `IsValidTransition` (đã đối chiếu: giống hệt).
- `Details.cshtml:120-128` — form POST `UpdateStatus` với `newStatus = (int)ns`.
- `TaiNgheVN.Web/Views/Account/OrderDetails.cshtml:8-24` — mảng `steps` + tuple label ("Chờ xử lý"…"Đã giao") và `switch` map `Model.Status → currentStep`, lặp lại `GetStatusName` (`OrdersController.cs:307-316`) và thứ tự `steps` trong Admin view (`Details.cshtml:26-33`).
- `TaiNgheVN.Web/Views/Account/MyOrders.cshtml:45-46` cũng hardcode logic "đang xử lý/đã giao" theo enum (ít rủi ro hơn, cùng dạng).

## Expected vs Actual
- **Expected**: Một nguồn sự thật duy nhất cho state machine (ví dụ `OrderStateMachine.NextStatuses(OrderStatus)` + display names trong Core hoặc service) được controller, view, API dùng chung; có unit test transition table.
- **Actual**: 3 bản sao thủ công ở controller + 2 view; không có test trực tiếp đối chiếu view với `IsValidTransition`.

## Failure scenario & impact
1. Dev thêm trạng thái `Refunded` (luồng RMA) và transition `Delivered → Refunded` vào `IsValidTransition`.
2. Quên sửa `Areas/Admin/Views/Orders/Details.cshtml:6-24` → admin không có nút chuyển Refunded trên UI dù BE cho phép; hoặc sửa view nhưng quên controller → admin bấm nút nhận lỗi "Không thể chuyển từ…".
3. Quên `Views/Account/OrderDetails.cshtml` → timeline khách không hiển thị bước mới (`currentStep` `_ => -1` làm mọi bước inactive, `90-105`).

## Drift dimension
- **Architecture/SSOT**: logic trạng thái phân tán ở presentation + controller.
- **Cross-layer**: UI capability list vs BE validation list.

## Recommended fix
- Đưa state machine vào Core (hoặc Web service dùng chung): `OrderStatusRules.NextStatuses(OrderStatus)`, `IsValidTransition(from,to)`, `GetStatusName`, `GetSteps()`; controller gọi `IsValidTransition`, view gọi `NextStatuses`/`GetStatusName`, timeline khách dùng cùng metadata.
- Thêm unit test cover toàn bộ transition table và test view/controller dùng chung nguồn (không hardcode trong `.cshtml`).

## Verification steps
1. Grep `OrderStatus` transition switch trong `.cshtml`/controller → sau fix chỉ còn 1 định nghĩa.
2. Thêm test `NextStatuses` khớp `IsValidTransition` cho tất cả cặp enum (6×6).
3. Render `/Admin/Orders/Details` ở từng trạng thái → nút hiển thị đúng tập `NextStatuses`; submit từng nút hợp lệ/không hợp lệ đúng guard.

## Links
- [[FLOW-ORDER-02_order-status-state-machine]]
- [[FLOW-ORDER-03_order-views-and-api]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `51034da` · **red_commit:** `3079d9b` · **baseline:** `b5054b5` (branch `fix/order-state-ssot`) · **integrator HEAD:** `04abf31`.
- **Root cause:** logic chuyển trạng thái đơn (structural transitions + guard payment-aware) bị copy/lặp trong nhiều view/controller (Admin Orders Details/Index/PrintInvoice, Dashboard/Reports, Account MyOrders/OrderDetails/Profile, Checkout Confirmation/Success, legacy Orders Index) → nút/trạng thái hiển thị lệch với backend `UpdateStatus` và giữa các màn hình.
- **Fix tóm tắt:** thêm `OrderStateMachine` (Core/Entities) SSOT: map structural `Pending→[Confirmed,Cancelled]`, `Confirmed→[Processing,Cancelled]`, `Processing→[Shipped,Cancelled]`, `Shipped→[Delivered]`, `Delivered/Cancelled→[]`; `IsValidTransition` derive từ map; `NextStatuses(Order)` payment/cancel-aware tái hiện đúng guard cũ (chặn MoMo Pending chưa thanh toán khỏi Confirmed; online Pending chặn Cancel; online Confirmed/Processing/Shipped chưa Paid chặn fulfillment nhưng Confirmed/Processing vẫn Cancel được; COD không đổi; BankTransfer Pending confirm vẫn cần code; Delivered+Refunded = không nút; RMA Refunded độc lập OrderStatus); refactor Admin OrdersController + 14 view/controller dùng SSOT (bỏ map lặp), giữ auth/ownership/antiforgery/UpdateStatus atomic/audit ADMIN-013.
- **Files changed (14):** `TaiNgheVN.Core/Entities/OrderStateMachine.cs` (mới), `Areas/Admin/Controllers/OrdersController.cs`, views `Areas/Admin/Views/Orders/Details.cshtml`, `Index.cshtml`, `PrintInvoice.cshtml`, `Areas/Admin/Views/Dashboard/Index.cshtml`, `Areas/Admin/Views/Reports/Index.cshtml`, `Views/Account/MyOrders.cshtml`, `OrderDetails.cshtml`, `Profile.cshtml`, `Views/Checkout/Confirmation.cshtml`, `Success.cshtml`, `Views/Orders/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_ORDER_005_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `3079d9b` (chỉ thêm test file) — red proof bởi code inspection: baseline rải map/guard trong view/controller, thiếu `OrderStateMachine` → test fail plausibly; HEAD → pass.
  - Targeted `AuditFix_ISSUE_ORDER_005` (worktree) → Total 28, Passed 28, Failed 0, Skipped 0; related 304/304 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 878, Failed 0, Skipped 0, Total 878; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-rma7 PASS (seq 636) · critic-7 PASS (seq 641) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** `OrderStateMachine` mô tả structural + payment guard cho UI/validate hiển thị; backend `UpdateStatus` vẫn có validator/conditional update riêng (không thay bằng state machine hoàn toàn — tránh rủi ro regression); view test source/model + controller, không browser E2E; một số badge/format phụ vẫn ở view; `NextStatuses` phụ thuộc `PaymentStatus` SSOT; test 6×6 transition table đầy đủ.
