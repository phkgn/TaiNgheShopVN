---
id: ISSUE-RMA-008
type: issue
severity: Medium
status: open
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
