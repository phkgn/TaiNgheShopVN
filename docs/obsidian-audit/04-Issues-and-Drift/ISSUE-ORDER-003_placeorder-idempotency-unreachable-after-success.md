---
id: ISSUE-ORDER-003
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: df01cea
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

## Fix Verification
- **Status:** fixed (wave 9) · **fix_commit:** `df01cea` · **red_commit:** `87d254b` · **baseline:** `1964904` (branch `fix/order-idem`, worktree `fix-order-idem`) · **merge HEAD:** `e81a3ea`.
- **Root cause:** `PlaceOrder` chạy empty-cart guard TRƯỚC idempotency check nên sau khi đơn thành công (cart clear) resubmit cùng key bị redirect `/Cart` thay vì `Success?orderId=old`; cache chỉ là `Session['Idem_'+key]` (không scope theo user) + static `InFlightOrders`, không persist nên session mới/restart/multi-instance không replay được và có thể tạo đơn trùng; `PlaceOrderJson` dùng cùng session cache với thứ tự khác; Index view render hidden key rỗng + JS chỉ sinh UUID client-side; không bound độ dài key.
- **Fix tóm tắt:** thêm `Order.IdempotencyKey` (nullable, max 64) + unique index `(UserId, IdempotencyKey)` qua migration `20261218070611_AddOrderIdempotencyKey`; centralize `NormalizeIdempotencyKey` (trim, empty→null, reject >64), `FindOrderByIdempotencyKeyAsync` (scope theo user), `CreateOrderAsync` trả `isReplay`; `PlaceOrder` resolve user + validate key + DB idempotency check TRƯỚC empty-cart guard → replay redirect `Success?orderId=existing`; `PlaceOrderJson` cùng check DB → trả `{success:true, orderId, redirectUrl}`; `CreateOrderAsync` re-check key bên trong transaction `Serializable` (SQLite `BEGIN IMMEDIATE`) trước stock/coupon/order, catch `DbUpdateException` unique-index race → rollback + re-query; bỏ static `InFlightOrders`/Session `Idem_*`; replay bỏ qua ClearCart/notify/email/payment side effects, không trừ stock/coupon lần 2; GET Index phát token Guid N server-side vào hidden input + JS giữ token server (fallback `crypto.randomUUID` nếu rỗng); giữ ownership/antiforgery/rate-limit/PRG + các fix ORDER-001/002/payment.
- **Files changed (8):** `TaiNgheVN.Core/Entities/Order.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Infrastructure/Migrations/20261218070611_AddOrderIdempotencyKey.cs` + `.Designer.cs` (mới), `TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Views/Checkout/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-ORDER-003_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `87d254b` (chỉ thêm test file) — targeted `AuditFix_ISSUE_ORDER_003` → Total 15, Passed 2, **Failed 13** (replay empty-cart redirect Index thay vì Success; fresh-session/restart/JSON/cross-endpoint/concurrent tạo duplicate hoặc fail; long-key tạo order; Index/ViewBag token thiếu; `Order.IdempotencyKey` thiếu; 2 pass = unknown-key empty-cart guard + same-key-different-user guard); red rerun độc lập seq 475 → 13 failed / 2 passed.
  - Targeted (worktree, real temp-file SQLite `MigrateAsync` + TaskCompletionSource concurrency) → Total 15, Passed 15, Failed 0, Skipped 0.
  - Regression (`ORDER-001 + ORDER-002 + PAYMENT-001/002/003 + DB-011 + ProductionHardening`) → 84/84 pass; pre-integration full `dotnet test TaiNgheVN.sln` → Passed 635, Failed 0, Skipped 0, Total 635.
  - `has-pending-model-changes` EXIT 0; fresh temp DB migrate APPLY lần 1 EXIT 0 (18 migrations incl `20261218070611_AddOrderIdempotencyKey`), lần 2 "No migrations were applied" EXIT 0.
  - Integrator wave 9 (seq 482, HEAD `e81a3ea`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 673, Failed: 0, Skipped: 0, Total: 673` (+53 từ wave 8); 18 migrations coherent; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB 11 applied + 7 pending deploy migrations.
- **Gate confirmations:** prover-order2 PASS (seq 473) · critic-8 PASS (seq 475) · integrator-4 wave 9 PASS (seq 482) · coordinator duyệt (seq 483).
- **Residual (non-blocking):** replay bỏ qua post-commit side effects — nếu request thắng commit order rồi crash trước email/admin notify/MoMo init, replay trả Success mà không gửi lại email/notify/tạo `PaymentTransaction` (Success view vẫn có PayWithMoMo retry; BankTransfer simulator redirect bị bỏ qua; idempotency tradeoff); unique composite index với `IdempotencyKey` nullable dựa SQLite coi NULL distinct (nếu chuyển SQL Server cần filtered index); key vẫn optional (request thiếu key tạo order NULL không replay protection; form/JSON chuẩn luôn gửi); early replay check chạy trước ModelState/cart/price validation (resubmit cùng key payload stale vẫn redirect đơn cũ của mình — intended, ownership theo UserId); catch `DbUpdateException` với key tồn tại map sang replay nếu order đã có (hiếm khi che lỗi DB khác); `CreateOrderAsync` mở transaction `Serializable` cho mọi order (kể cả không key, SQLite-only); view/JS token test là source-text, không browser E2E.
