---
id: ISSUE-CART-012
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 48bb787
source_files:
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Models/VnPhoneAttribute.cs
  - TaiNgheVN.Core/Validation/VnPhone.cs
  - TaiNgheVN.Tests/Phase2FixTests.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/cross-layer
  - dimension/edge-cases
---

# ISSUE-CART-012 — Input SĐT ở Checkout có `pattern="0[0-9]{9,10}"` trong khi rule `VnPhone`/JS/BE chấp nhận số có khoảng trắng/gạch nối → FE chặn giá trị hợp lệ

## Summary
Ô `ShippingPhone` ở `Views/Checkout/Index.cshtml:149` có HTML5 `pattern="0[0-9]{9,10}"` (chỉ chữ số). Trong khi đó rule chuẩn `VnPhone.DigitsOnly/IsValid` (`VnPhone.cs:9-24`) bỏ mọi ký tự không phải số rồi mới kiểm tra 10–11 chữ số bắt đầu 0; JS adapter `vnphone` (`Checkout/Index.cshtml:251-255`) cũng strip non-digit; test `Phase2FixTests.cs:59-60` khẳng định `"0901 234 567"` và `"090-123-4567"` là **hợp lệ**. Form `checkoutForm` không có `novalidate` (`:48`), nên trình duyệt chạy HTML5 constraint validation trước khi bắn sự kiện `submit`; giá trị có khoảng trắng/dấu chấm/gạch nối bị browser chặn với thông báo native (tiếng Anh/không khớp `data-val-vnphone`), dù BE và chính JS validator chấp nhận. Đồng thời thông báo lỗi JSON (`CheckoutController.cs:1066`) mô tả rule hẹp hơn thực tế ("09xx/03xx 10 số").

## Severity rationale
Low: không gây dữ liệu sai hay lỗ hổng; là drift UX/FE–BE khiến một số định dạng SĐT hợp lệ theo rule không submit được qua UI (user phải xoá khoảng trắng/dấu gạch), thông báo lỗi native khác thông báo server, và gây mâu thuẫn khi bảo trì rule. Ảnh hưởng nhỏ tới conversion ở form checkout.

## Evidence (`[Verified]`)
- `Views/Checkout/Index.cshtml:149` — `<input asp-for="ShippingPhone" ... pattern="0[0-9]{9,10}" inputmode="tel" autocomplete="tel" />`.
- `Views/Checkout/Index.cshtml:48` — `<form asp-action="PlaceOrder" method="post" id="checkoutForm">` (không `novalidate`).
- `Views/Checkout/Index.cshtml:251-255` — JS `vnphone`: `String(value||'').replace(/\D/g,'')` rồi kiểm tra length 10/11 và `charAt(0) === '0'` → chấp nhận dấu phân cách.
- `VnPhone.cs:9-24` — `DigitsOnly` + `IsValid` giống JS.
- `Phase2FixTests.cs:57-66` — test khẳng định `"0901 234 567"` true, `"090-123-4567"` true.
- `VnPhoneAttribute.cs:14-22` — server message "Số điện thoại không hợp lệ (VD: 0901234567)."; chỉ emit `data-val-vnphone`, không kiểm soát `pattern`.
- `CheckoutController.cs:1066` — message JSON "(09xx/03xx 10 số)" mâu thuẫn rule 10–11 số bất kỳ đầu 0.
- `Views/Addresses/Create.cshtml:34-38`, `Edit.cshtml:34-38` — không có `pattern`/`VnPhone` (xem ISSUE-CART-006).

## Expected vs Actual
- **Expected**: FE dùng cùng rule `VnPhone` (cho phép dấu phân cách khi nhập, báo lỗi tiếng Việt thống nhất từ `data-val-vnphone`), không thêm ràng buộc HTML native mâu thuẫn; message JSON phản ánh đúng rule 10–11 số bắt đầu 0.
- **Actual**: Native pattern chỉ cho digits; nhập `"090 123 4567"` bị browser chặn submit ngay, dù JS adapter và server coi là hợp lệ; nếu bypass HTML (DevTools xoá pattern) request vẫn thành công → FE/BE không nhất quán.

## Failure scenario & impact
1. User nhập SĐT `"0901 234 567"` (thói quen nhập có khoảng trắng) vào ô Số điện thoại ở Checkout.
2. Bấm "Đặt hàng": browser chạy constraint validation trên `pattern`, chặn submit và hiện tooltip mặc định ("Please match the requested format") — sự kiện `submit` của form (gồm double-submit guard `:370-387`) thậm chí không chạy.
3. User không hiểu vì format trông đúng; nếu xoá khoảng trắng `"0901234567"` thì đặt hàng được. Nếu sửa HTML/pattern hoặc gọi API JSON trực tiếp thì cùng giá trị lại hợp lệ → hành vi không nhất quán.

## Drift dimension
- Cross-layer contract/validation drift: UI HTML pattern vs JS adapter vs BE `VnPhone` vs test.
- Edge cases/input format: số có separator, số 11 chữ số.
- UX consistency/error messaging.

## Recommended fix
- Bỏ `pattern="0[0-9]{9,10}"` khỏi input (để `data-val-vnphone` + adapter JS lo validation và hiển thị thông báo tiếng Việt), hoặc đổi pattern chấp nhận separator: `pattern="[0-9\s.\-]{10,15}"` kèm JS/BE kiểm tra số chữ số; tốt nhất để attribute `data-val-vnphone` là nguồn duy nhất.
- Đồng bộ message trong `PlaceOrderJson` (`CheckoutController.cs:1066`) với `VnPhoneAttribute` (10–11 số bắt đầu 0).
- Thêm test FE (hoặc HTML assertion) đảm bảo input không có pattern mâu thuẫn; test controller chấp nhận `"0901 234 567"`.

## Verification steps
1. Chạy app (Development), mở `/Checkout`, nhập SĐT `"0901 234 567"`, bấm "Đặt hàng" → trước fix bị browser chặn submit với lỗi pattern native; sau fix request được gửi và thành công (hoặc lỗi server tiếng Việt nếu không hợp lệ theo `VnPhone`).
2. Kiểm tra `document.querySelector('#ShippingPhone').validity.patternMismatch` → trước fix true, sau fix false với giá trị có khoảng trắng.
3. POST trực tiếp `PlaceOrderJson` với `shippingPhone:"0901 234 567"` → server chấp nhận (chứng minh FE trước đây chặn oan).
4. Kiểm tra thông báo lỗi server cho số sai (`"123"`) hiển thị đúng tiếng Việt từ `VnPhoneAttribute`.

## Links
- [[BR-CART-05_address-phone-and-field-validation]]
- [[BR-CART-08_checkout-request-validation-and-abuse-guards]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `48bb787` · **red_commit:** `8efee47` · **baseline:** `b5054b5` (branch `fix/phone-pattern`) · **integrator HEAD:** `04abf31`.
- **Root cause:** input `ShippingPhone` có `pattern="0[0-9]{9,10}"` native HTML chạy TRƯỚC jQuery validator adapter → chặn submit với số có khoảng trắng/gạch/chấm mà backend `VnPhone` vẫn chấp nhận (strip non-digit); message/rule FE–BE lệch nhau.
- **Fix tóm tắt:** bỏ hẳn attribute `pattern` trên `ShippingPhone` (giữ `asp-for`, `data-val-*`, `inputmode="tel"`, `autocomplete="tel"`, `asp-validation-for`), để adapter `vnphone` strip `\D` accept 10/11 số bắt đầu 0; thêm `VnPhone.ValidationMessage` SSOT dùng chung cho `VnPhoneAttribute`, message JSON `PlaceOrderJson` (1 dòng) và JS toast; helper text cập nhật ví dụ có khoảng cách; giữ server validation VnPhone + các validation khác.
- **Files changed (5):** `TaiNgheVN.Core/Validation/VnPhone.cs`, `TaiNgheVN.Web/Models/VnPhoneAttribute.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Views/Checkout/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_CART_012_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `8efee47` (chỉ thêm test file) — red proof bởi code inspection: baseline còn `pattern` trên input + message không share constant → test fail plausibly; HEAD → 8/8 pass.
  - Targeted `AuditFix_ISSUE_CART_012` (worktree) → Total 8, Passed 8, Failed 0, Skipped 0; related 45/45 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 858, Failed 0, Skipped 0, Total 858; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 644) · critic-7 PASS (seq 646) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** validate client dựa jQuery unobtrusive adapter `vnphone` (nếu JS lỗi/disabled thì submit lên server vẫn được `VnPhone` validate); pattern native đã bỏ nên browser không chặn trước — trải nghiệm không-js phụ thuộc server message; `VnPhone.ValidationMessage` là chuỗi tiếng Việt chung, không có biến thể theo ngữ cảnh; test view source/model, không browser E2E; không đổi format số lưu DB/normalize (vẫn strip `\D` ở server).
