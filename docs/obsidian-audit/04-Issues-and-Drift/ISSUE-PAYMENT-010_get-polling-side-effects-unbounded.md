---
id: ISSUE-PAYMENT-010
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/payment
  - drift/architecture
  - drift/edge-cases
  - drift/operations
---

# ISSUE-PAYMENT-010 — GET `Success`/`PaymentStatus` thực hiện ghi state và gọi MoMo query mỗi ~3 giây, không giới hạn

## Summary
[Verified] Hai endpoint GET (`Checkout/Success`, `Checkout/PaymentStatus`) vừa render/đọc vừa thực hiện side effect: gọi `QueryPaymentAsync` ra ngoài và `ConfirmMoMoOrderIfPendingAsync` ghi DB. Trang Success poll `PaymentStatus` mỗi 3 giây (`setInterval` + focus/visibility); throttle server chỉ 2 giây (`LastMoMoQueryAt`), không có backoff/cap số lần/thời lượng. Với HttpClient timeout 15s và timeout MoMo, mỗi request poll có thể giữ một request/thread tới 15s; một trang mở lâu tạo query ngoài liên tục tới MoMo.

## Severity rationale
Low: đúng chức năng (và cần để bù IPN localhost) nhưng vi phạm HTTP safe-method semantics (GET mutate state), tạo tải ngoài/DB không giới hạn theo thời gian khách để tab mở, dễ bị lợi dụng để dội request vào MoMo Query API (kể cả khi chỉ owner gọi) và làm chậm trang Success lần đầu nếu MoMo chậm.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1189-1206` (`Success` GET): gọi `await TrySyncMoMoOrderStatusAsync(order, ...)` khi MoMo + Pending — có thể `ConfirmMoMoOrderIfPendingAsync` (`620`) ghi `Order.Status`/log.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:974-989` (`PaymentStatus` GET): gọi `TrySyncMoMoOrderStatusAsync` (`985`) rồi trả JSON.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:600-605`: throttle chỉ 2s `(now - lastAt).TotalSeconds < 2`; mỗi lần vượt ngưỡng gọi `QueryPaymentAsync`.
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:353-355`: `setInterval(checkStatus, 3000)`; `345-351`: gọi thêm khi click nút check/focus/visibilitychange; không giới hạn số lần, không dừng khi lỗi mạng; chỉ dừng khi `status !== 'Pending'` hoặc `stopped`.
- `TaiNgheVN.Web/Program.cs:196-199`: `client.Timeout = TimeSpan.FromSeconds(15)`; `MoMoPaymentService.cs:204-208` trả failure khi timeout → `TrySync...` false; poll tiếp 3s sau.
- `PaymentStatus` không có `EnableRateLimiting("checkout")` (chỉ áp cho các POST `CheckoutController.cs:343, 690, 1024, 1234`); chỉ chịu global 200 req/phút/IP (`Program.cs:77-86`).

## Expected vs Actual
- Expected: GET không ghi state; việc đồng bộ/confirm nên nằm ở IPN/webhook (server-to-server) hoặc một action POST/worker rõ ràng; polling nếu buộc giữ thì có backoff (vd 3s→5s→10s→30s, dừng sau vài phút), trả cache/backoff status cho client, và giới hạn tần suất query MoMo theo order; query ngoài không chặn render GET (hoặc chỉ chạy ngầm có cache).
- Actual: GET vừa đọc vừa ghi DB/gọi MoMo; poll cố định 3s vô hạn; throttle chỉ 2s.

## Failure scenario & impact
[Verified theo code]:
- Khách mở trang Success đơn MoMo Pending (quên đóng tab) → server gọi MoMo Query API ~20 lần/phút/đơn/tab vô thời hạn; nhiều khách mở tab → tăng traffic ra MoMo và request DB/poll nội bộ; nếu MoMo chậm/timeout 15s, các request poll trùng (focus + interval) có thể chồng nhau vì JS không có cờ in-flight (`checkStatus` không chặn gọi đồng thời) → dồn request 15s.
- GET bị prefetch/crawler/link-preview (nếu lộ link Success) có thể kích hoạt query/ghi trạng thái không do ý muốn khách — xác suất thấp vì cần cookie auth.
- Liking: `markPaid` xóa panel ngay khi thấy status khác Pending (xem [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]]).

## Drift dimension
Architecture (HTTP method semantics, side effect trong GET) + edge cases/operational load + state sync (confirm phụ thuộc poll thay vì event/IPN tin cậy).

## Recommended fix
1. Chuyển việc query/confirm MoMo sang: IPN ưu tiên (đảm bảo `IpnBaseUrl` public khi production) + background reconciliation job cho giao dịch Pending quá N phút; GET `Success`/`PaymentStatus` chỉ đọc DB trạng thái đã lưu.
2. Nếu vẫn giữ lazy query trong GET như fallback: chỉ query khi lần cuối > 10–15s và chưa quá K lần/đơn (lưu trong DB/cache); thực thi ngoài critical path render hoặc trả `202/queued` và client backoff.
3. FE: thêm cờ `inFlight` chống chồng request, backoff 3s→5s→10s→30s, dừng poll sau 5–10 phút và đổi sang nút "Kiểm tra lại"; tạm dừng khi ẩn tab.
4. Áp rate limit riêng (theo user/order) cho endpoint poll; trả `Retry-After`/`nextPollMs`.

## Verification steps
- Đơn MoMo Pending mở Success 5 phút → đếm số query MoMo/DB: phải bị giới hạn/backoff theo thiết kế; không next 4s liên tục.
- Gửi IPN thành công khi không ai mở trang Success → đơn vẫn `Confirmed` (không phụ thuộc poll).
- Gọi GET `PaymentStatus` cho order Pending khi chưa đủ interval → không gọi MoMo/không ghi DB; response chỉ đọc trạng thái hiện có.
- Kiểm tra concurrent `checkStatus` không tạo request chồng (DevTools/network).

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]]
- Liên quan: [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]], [[ISSUE-PAYMENT-009_static-session-momo-state]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]]
- Tổng hợp: [[00-Audit-Dashboard]]
