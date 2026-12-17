---
id: ISSUE-PRICING-006
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Views/Account/OrderDetails.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
  - dimension/state-sync
---

# ISSUE-PRICING-006 — UI hiển thị "+PointsEarned điểm" cho đơn Pending/Cancelled dù điểm chỉ được cộng khi Delivered

## Summary
Theo rule tích điểm (BR-PRICING-04), `Order.PointsEarned` chỉ là **số điểm dự kiến**; điểm thực tế chỉ cộng vào `AppUser.MembershipPoints` khi Admin chuyển đơn sang `Delivered` (`Admin/OrdersController.cs:157-164`), đơn bị hủy (`Cancelled`) không bao giờ được cộng. Tuy nhiên `Views/Account/OrderDetails.cshtml:75-78` (và dead view `Views/Orders/Details.cshtml:63-67`, Admin `Details.cshtml:257-261`) hiển thị `+@Model.PointsEarned điểm` **không phân biệt trạng thái**, nên khách thấy như đã nhận điểm khi đơn còn Pending/Confirmed/Processing/Shipped hoặc đã Cancelled. `Checkout/Success.cshtml:260-265` thì ghi đúng ("sẽ nhận … sau khi giao thành công").

## Severity rationale
- **Low**: chỉ sai hiển thị/phản ánh trạng thái, không thay đổi số dư điểm thật. Nhưng gây hiểu nhầm về quyền lợi/membership, tăng ticket CSKH ("tôi thấy +15 điểm mà tài khoản không tăng"), và với đơn Cancelled hiển thị điểm "ma" trái quy tắc nghiệp vụ.

## Evidence (`[Verified]`)
- **Điểm chỉ cộng khi Delivered:** `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:157-164`:
  `if (newStatus == OrderStatus.Delivered && oldStatus != OrderStatus.Delivered && !string.IsNullOrEmpty(order.UserId) && order.PointsEarned > 0) { buyer.MembershipPoints += order.PointsEarned; }`.
- **Cancel không cộng/trừ điểm:** `AccountController.CancelOrder:505-507` (chỉ hoàn stock + trả lượt coupon, không đụng `MembershipPoints` vì đơn Pending chưa từng cộng); `Areas/Admin/Controllers/OrdersController.cs:135-164` nhánh `Cancelled` không cộng điểm.
- **UI hiển thị bất kể trạng thái:**
  - `Views/Account/OrderDetails.cshtml:73-79` — header luôn `@if (Model.PointsEarned > 0) { ... +@Model.PointsEarned điểm ... }`, không kiểm tra `Model.Status == OrderStatus.Delivered` (hoặc `Cancelled`). Cùng trang vẫn có block `@if (Model.Status == OrderStatus.Cancelled)` (L84-89) nhưng badge điểm nằm ngoài block.
  - `Views/Orders/Details.cshtml:63-67` — `@if (Model.PointsEarned > 0) ... +@Model.PointsEarned điểm` (view này không được render do `OrdersController.Details` luôn redirect — xem [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]]).
  - `Areas/Admin/Views/Orders/Details.cshtml:257-261` — hiển thị `+@Model.PointsEarned điểm` với nhãn "Điểm tích lũy" (có thể chấp nhận là thông tin dự kiến nhưng không ghi rõ trạng thái).
- **Nguồn hiển thị đúng:** `Views/Checkout/Success.cshtml:260-265` — "Bạn sẽ nhận X điểm tích lũy sau khi đơn hàng được giao thành công."
- **Dead view ghi sai thời điểm:** `Views/Checkout/Confirmation.cshtml:107-112` — "Bạn được cộng X điểm tích lũy" (không có action render, nhưng nếu tái dùng sẽ sai).
- **API:** `Api/OrdersApiController.cs:61` trả `PointsEarned` raw cho mọi trạng thái (client phải tự hiểu là dự kiến; contract không có cờ/trạng thái "credited").

## Expected vs Actual
- **Expected:** Với đơn `Delivered`: hiển thị điểm đã cộng. Với đơn chưa Delivered (Pending/Confirmed/Processing/Shipped): hiển thị "Dự kiến +X điểm sau khi giao thành công" (hoặc ẩn). Với đơn `Cancelled`: **không** hiển thị điểm như đã nhận (ẩn hoặc ghi 0/đã hủy). API nên trả kèm trạng thái điểm (credited/pending) hoặc chỉ trả điểm đã cộng.
- **Actual:** `Account/OrderDetails.cshtml` luôn hiển thị `+PointsEarned điểm` cho mọi trạng thái, kể cả Cancelled.

## Failure scenario & impact
1. Khách đặt đơn COD 1.500.000₫ → `PointsEarned = 150` (ví dụ). Mở "Chi tiết đơn" ngay khi Pending → thấy "+150 điểm" cạnh ngày đặt; vào Profile thấy `MembershipPoints` không tăng (vẫn hạng Đồng).
2. Khách tự hủy đơn Pending trong 7 ngày (`Account/CancelOrder`); vẫn vào được `OrderDetails` của đơn Cancelled (danh sách `MyOrders` gồm cả Cancelled) → vẫn thấy "+150 điểm" dù đơn đã hủy và không bao giờ được cộng.
3. Khách gửi CSKH hoặc so với `Order.PointsEarned` trong API `/api/orders/{id}` (trả `PointsEarned` raw) → tưởng hệ thống mất điểm.
4. Admin xem `Admin/Orders/Details` đơn Cancelled vẫn thấy "+150 điểm" → dễ xác nhận sai khi đối soát.

## Drift dimension
- **Business logic consistency / state sync** (UI đọc snapshot `PointsEarned` như trạng thái "đã cộng" trong khi credit event chỉ xảy ra ở transition `Delivered`).
- **Cross-layer contract** (API trả `PointsEarned` không kèm trạng thái credited).

## Recommended fix
1. Trong `Views/Account/OrderDetails.cshtml:75-78`: chỉ hiển thị điểm đã cộng khi `Model.Status == OrderStatus.Delivered` (lưu ý đơn Delivered sau khi bị return/revoke vẫn là Delivered — có thể hiển thị "đã cộng khi giao" hoặc tham chiếu `ReturnRequest`); với trạng thái khác hiển thị `Dự kiến +X điểm sau khi giao`; với `Cancelled` thì ẩn hoặc `0 điểm (đơn đã hủy)`.
2. Làm tương tự `Views/Orders/Details.cshtml:63-67` (hoặc xoá view dead cùng ISSUE-ORDER-006) và Admin `Orders/Details.cshtml:257-261` (ghi rõ "dự kiến / đã cộng").
3. Thêm helper/ViewModel `PointsCredited` (suy từ status hoặc lưu cờ/ledger điểm) dùng thống nhất UI + API; đánh dấu `pointsCredited` trong `Api/OrdersApiController` response để client không hiểu nhầm.
4. (Lâu dài) bảng ledger điểm (xem [[ISSUE-RMA-006_points-clawback-silent-cap]]) làm nguồn chân lý cho "đã cộng/chưa cộng/đã thu hồi".

## Verification steps
1. Tạo đơn mới (Pending) → mở `/Account/OrderDetails/{id}`: không hiển thị như đã cộng; hiển thị "dự kiến" hoặc ẩn.
2. Chuyển đơn Pending→Cancelled (khách hoặc admin) → trang chi tiết không còn badge "+X điểm" như đã nhận.
3. Chuyển Shipped→Delivered → hiển thị điểm đã cộng; Profile `MembershipPoints` tăng đúng `PointsEarned`.
4. Gọi `/api/orders/{id}` ở các trạng thái: `pointsCredited` (nếu thêm) phản ánh đúng trạng thái; UI khớp API.

## Links
- Source rule: [[BR-PRICING-04_membership-points-and-tier-perks]]
- Related: [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]], [[ISSUE-RMA-006_points-clawback-silent-cap]], [[FLOW-ORDER-03_order-views-and-api]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]
