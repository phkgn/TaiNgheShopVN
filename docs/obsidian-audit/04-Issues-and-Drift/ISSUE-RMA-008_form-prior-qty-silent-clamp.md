---
id: ISSUE-RMA-008
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 62c38d7
source_files:
  - TaiNgheVN.Web/Views/Returns/Create.cshtml
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
tags:
  - audit/rma
  - issue
  - contract-drift
  - ux
---

# ISSUE-RMA-008 — Form tạo return không trừ SL đã yêu cầu trước đó; BE clamp im lặng vẫn báo thành công

## Summary
`Views/Returns/Create.cshtml` render `max="@item.Quantity"` (toàn bộ SL đã mua) và checkbox tự set SL = full SL đã mua, không biết các ReturnRequest `Pending/Approved/Completed` trước đó của cùng đơn. BE clamp `q = Math.Min(q, oi.Quantity - already)` nhưng không thông báo đã giảm; nếu còn ít nhất 1 dòng thì vẫn trả "Đã gửi yêu cầu đổi trả" như đúng yêu cầu khách chọn.

## Severity rationale
- **Medium**: cross-layer validation drift giữa form và BE → khách tưởng đã yêu cầu trả đủ SL nhưng thực tế bị cắt âm thầm; không gây mất tiền trực tiếp nhưng gây tranh chấp/refund thiếu và vòng lặp yêu cầu mới. (Nếu còn 0 SL thì BE báo lỗi chung, vẫn không giải thích món nào.)

## Evidence
- `TaiNgheVN.Web/Views/Returns/Create.cshtml:48` — `data-max="@item.Quantity"`; `:61` — `max="@item.Quantity"`; `:89-94` — checkbox checked set `quantity.value = this.dataset.max`.
- `TaiNgheVN.Web/Views/Returns/Create.cshtml:43-66` — loop chỉ trên `Model.OrderItems`, không hiển thị prior requests hay remaining qty.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:78-93` — tính `priorQty` từ các request `Status != Rejected`, `q = Math.Min(q, oi.Quantity - already)`, bỏ dòng nếu `q <= 0`; không trả cảnh báo/điều chỉnh về view.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:94-98,109` — chỉ báo lỗi khi `lines.Count == 0`; nếu còn dòng thì `TempData["Success"] = "Đã gửi yêu cầu đổi trả..."` không nêu SL thực nhận.
- `TaiNgheVN.Web/Controllers/ReturnsController.cs:45-57` — `GET Create` không truyền thông tin prior/remaining vào model (view nhận `Order`).

## Expected vs Actual
- **Expected**: form hiển thị SL còn có thể trả (`Quantity − đã yêu cầu chưa bị từ chối`), disable/ẩn món đã trả hết, chặn submit vượt remaining; BE trả lỗi hoặc thông báo rõ số lượng đã điều chỉnh.
- **Actual**: form luôn cho chọn tới SL đã mua; BE âm thầm giảm xuống phần còn lại và vẫn báo thành công.

## Failure scenario & impact
- Đơn có item A SL 2. Khách đã gửi request trả 1 (Pending/Approved). Vào lại Create, form vẫn hiện "Đã mua x2", `max=2`; tick checkbox → qty=2; submit → BE clamp còn 1 và báo "Đã gửi yêu cầu đổi trả" thành công.
- Khách chờ hoàn tiền 2 món với 2 request (1+1) dù nghĩ chỉ 1 request SL 2; hoặc nếu prior đã lấy hết, tick món đó + không tick món khác → lỗi "Chưa chọn món nào (hoặc số lượng vượt quá...)" khó hiểu.
- **Impact**: kỳ vọng khách lệch thực tế; tăng số request/admin workload; tăng bề mặt cho race ISSUE-RMA-002.

## Drift dimension
- Cross-layer contract/validation drift (UI/FE vs BE); UX edge cases.

## Recommended fix
1. Tạo `ReturnCreateViewModel` chứa các dòng với `PurchasedQty`, `PriorRequestedQty`, `RemainingQty`, `PriorRequests`; view dùng `max = RemainingQty`, disable dòng có `RemainingQty == 0`, hiển thị ghi chú các request trước.
2. BE validate chặt: nếu `q > remaining` trả lỗi rõ theo từng món (không im lặng clamp), hoặc trả về thông báo "đã điều chỉnh còn X".
3. Hiển thị danh sách request gần đây của đơn ngay trên trang Create để khách nắm trạng thái.

## Verification steps
- Seed đơn Delivered có item SL 2 + 1 ReturnRequest Pending SL 1 → GET Create: ô qty max phải là 1 (không phải 2), có thông báo đã yêu cầu 1.
- POST qty=2 cho item còn remaining=1 → BE trả lỗi điều chỉnh/vượt, không tạo request mới (hoặc tạo đúng 1 kèm thông báo rõ); không được báo success mơ hồ.
- Seed prior full SL → món bị disable/remaining 0 và không submit được.

## Links
- Source flow: [[FLOW-RMA-01_return-request-creation]]
- Related: [[ISSUE-RMA-002_create-race-over-request]]

## Fix Verification
- **Status:** fixed (wave 7C) · **fix_commit:** `62c38d7` · **red_commit:** `537711c` · **baseline:** `a1c3bd6` (branch `fix/rma-prior-ui`, worktree `fix-rma-prior-ui`) · **merge HEAD:** `422ea41`.
- **Root cause:** form `Returns/Create` dùng `max = item.Quantity` (tổng đã mua) thay vì số còn lại sau các request trước; GET không hiển thị prior/remaining; POST (sau RMA-002 đã reject overflow) trả lỗi chung không nêu sản phẩm/remaining → UI để user chọn vượt và lỗi khó hiểu.
- **Fix tóm tắt:** `SumPriorQuantities` dùng chung cho GET (display) và POST (validate trong transaction Serializable), chỉ cộng request `Status != Rejected` (Pending/Approved/Completed; bỏ Rejected), bỏ qty ≤ 0, cộng theo `OrderItemId`; GET trả `ReturnCreateViewModel` với `PurchasedQty/PriorRequestedQty/RemainingQty/CanReturn` + danh sách prior requests; view dùng `max`/`data-max` = `RemainingQty`, disable khi remaining 0, disable submit khi không còn dòng nào, hiển thị bảng prior + thời gian local; POST reject toàn bộ request nếu `q > remaining` với lỗi nêu tên sản phẩm + "còn lại {remaining}/{purchased}", rollback tx, redirect Create kèm `TempData["Error"]`, không tạo ReturnRequest; giữ nguyên RMA-002 transaction/idempotency/ownership/eligibility/antiforgery.
- **Files changed (3):** `TaiNgheVN.Web/Controllers/ReturnsController.cs`, `TaiNgheVN.Web/Views/Returns/Create.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-RMA-008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `537711c` (chỉ thêm 7-test file) — red proof bởi code inspection: baseline GET trả `View(order)` (thiếu `Lines`/remaining), view còn `max="@item.Quantity"`, lỗi overflow không nêu tên sản phẩm → cả 7 test fail trên baseline.
  - Targeted `AuditFix_RMA008` (class `AuditFix_RMA008_Tests`; filter `AuditFix_ISSUE_RMA_008` không match) → Total 7, Passed 7, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 512, Failed 0, Skipped 0, Total 512; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7C PASS seq 364 (HEAD `422ea41`): build succeeded 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 532, Failed: 0, Skipped: 0, Total: 532`; 15 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 4 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 334) · critic-7 PASS (seq 341) · integrator-4 wave 7C PASS (seq 364) · coordinator duyệt (seq 366).
- **Residual (non-blocking):** issue mô tả BE clamp im lặng cũ nhưng baseline đã reject overflow sau RMA-002 — fix chủ yếu hoàn thiện form remaining/prior + lỗi rõ ràng và giữ semantics reject-not-clamp; prior history query filter theo `OrderId` (order đã ownership-check) và cố ý hiển thị cả Rejected trong bảng lịch sử nhưng loại khỏi math; view contract test là source-text, không render Razor HTTP; qty ≤ 0 vẫn báo chung "Chưa chọn món nào..."; thứ tự validate reason trước ownership/eligibility giữ như RMA-002; tên sản phẩm prior không còn trong order hiện tại fallback "Sản phẩm".
