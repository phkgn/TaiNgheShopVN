---
id: ISSUE-ORDER-003
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
tags:
  - audit/order
  - audit/issue
  - dimension/architecture
  - dimension/edge-cases
---

# ISSUE-ORDER-003 — `PlaceOrder` idempotency không bao giờ replay được sau khi đơn thành công (empty-cart guard chạy trước)

## Summary
Trong `CheckoutController.PlaceOrder`, guard "giỏ hàng trống" (`346-351`) nằm **trước** idempotency check (`356-363`). Sau khi đơn đầu tiên thành công, cart bị `ClearCart()` (`525`) → khi browser Back và submit lại cùng `idempotencyKey`, request rơi vào empty-cart guard và bị redirect `/Cart` với lỗi "Giỏ hàng trống", **không** về `Success?orderId=<đơn cũ>`. Ngược lại `PlaceOrderJson` kiểm tra idempotency (`1032-1038`) trước cart check (`1071-1072`) nên replay đúng. Hệ quả: khách hiểu nhầm đơn chưa tạo, thêm lại giỏ và đặt lần nữa → đơn trùng. Ngoài ra cache idempotency chỉ nằm trong `Session` + dictionary static trong process (mất khi restart, không chia sẻ đa instance; server không bắt buộc key).

## Severity rationale
Medium: không trực tiếp gây mất dữ liệu nhưng phá vỡ cam kết chống double-submit/back-resubmit ở đường form chính (UI checkout dùng `PlaceOrder`), dẫn tới khả năng tạo đơn trùng/trừ kho trùng khi khách retry; rủi ro tăng nếu chạy nhiều instance hoặc restart giữa chừng.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:346-351` — `var items = _cart.GetCart(); if (items.Count == 0) { TempData["Error"] = "Giỏ hàng trống."; return RedirectToAction("Index", "Cart"); }`
- `CheckoutController.cs:356-363` — idempotency check `Session["Idem_" + idempotencyKey]` chỉ chạy **sau** guard trên.
- `CheckoutController.cs:524-525` — sau khi tạo đơn thành công: `_cart.ClearCart();`.
- `CheckoutController.cs:509-510` — `Session.SetString("Idem_" + idempotencyKey, order.Id)` (key lưu sau khi tạo đơn).
- So sánh `CheckoutController.cs:1032-1038` (`PlaceOrderJson` idempotency check) vs `1071-1072` (cart check) → thứ tự ngược lại.
- `CheckoutController.cs:180` — `static readonly ConcurrentDictionary<string, byte> InFlightOrders = new();` (in-process); `496-497` lock chỉ khi key không rỗng; signature `344` `string? idempotencyKey = null` không bắt buộc.
- `TaiNgheVN.Web/Views/Checkout/Index.cshtml:367-369,386` — JS sinh `crypto.randomUUID()` mỗi lần load trang và gửi kèm hidden input `idempotencyKey`; không lưu/khôi phục key theo giỏ/đơn.

## Expected vs Actual
- **Expected**: Resubmit cùng idempotency key (kể cả sau khi cart đã clear) trả về đơn đã tạo (redirect `Success?orderId=<id>` hoặc JSON idempotent); idempotency lưu bền (DB/unique index) để chống cả multi-instance/restart.
- **Actual**: `PlaceOrder` trả về `/Cart` + "Giỏ hàng trống"; idempotent replay không đạt được; `PlaceOrderJson` hoạt động đúng thứ tự.

## Failure scenario & impact
1. Khách đặt hàng thành công (đơn #100, cart bị clear, session `Idem_<key>=100`).
2. Mạng chậm/khách bấm Back rồi submit lại form (cùng key vì trang cũ trong history có thể giữ key cũ nếu không reload lại từ server; hoặc retry request cũ) → server thấy cart rỗng → redirect `/Cart` "Giỏ hàng trống".
3. Khách tưởng đơn lỗi, thêm lại sản phẩm, đặt lại → đơn #101 trùng, trừ kho lần 2.
4. Nếu app chạy >1 instance hoặc restart giữa 2 request cùng key: `InFlightOrders` + session cache không đủ; không có unique constraint trên DB để chặn 2 đơn cùng key.

## Drift dimension
- **Business logic / edge cases**: thứ tự guard giữa 2 endpoint cùng nghiệp vụ khác nhau.
- **Cross-layer contract (UI/FE/BE)**: FE gửi key nhưng BE form path không replay được.
- **Architecture/state sync**: idempotency state không bền, phụ thuộc session/process.

## Recommended fix
- Chuyển idempotency check ở `PlaceOrder` lên **trước** empty-cart guard (giống `PlaceOrderJson`), trả redirect `Success` nếu key đã map tới đơn thuộc user.
- Lưu idempotency key bền vững: thêm cột `Orders.IdempotencyKey` (unique theo `UserId+Key`) hoặc bảng riêng lưu `(UserId, Key, OrderId)`, set trong cùng transaction tạo đơn; catch unique violation để trả đơn cũ. Đây là cách chống double-submit đa instance/restart.
- Cân nhắc server bắt buộc key (hoặc sinh/validate) cho `PlaceOrder`/`PlaceOrderJson`.

## Verification steps
1. Tạo đơn thành công với key K; gửi lại cùng POST `PlaceOrder` (cart đã clear, key K) → sau fix phải 302 tới `/Checkout/Success?orderId=<id>` (trước fix: 302 `/Cart` + Error).
2. Gửi 2 POST song song cùng key K qua 2 DbContext/instance khác nhau → chỉ 1 Order được tạo nhờ unique index.
3. Test `PlaceOrderJson` với key đã dùng → trả `{success:true, orderId: cũ, …}` như hiện tại.

## Links
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
