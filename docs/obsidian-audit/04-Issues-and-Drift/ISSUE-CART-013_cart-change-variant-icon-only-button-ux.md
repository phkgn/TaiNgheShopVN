---
id: ISSUE-CART-013
type: issue
severity: Low
status: open
created_at: 2026-12-23
source_files:
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
  - TaiNgheVN.Web/Controllers/CartController.cs
tags:
  - audit/cart
  - audit/issue
  - audit/ux
  - dimension/ui-ux
---

# ISSUE-CART-013 — Nút xác nhận đổi biến thể ở Giỏ hàng chỉ dùng icon `bi-arrow-repeat` không nhãn chữ → dễ nhầm với nút tải lại

## Summary
Trong trang Giỏ hàng (`Views/Cart/Index.cshtml:81-98`), mỗi dòng sản phẩm có biến thể hiển thị form `POST /Cart/ChangeVariant` gồm dropdown `<select name="newVariantId">` và nút submit chỉ chứa icon vòng lặp `<i class="bi bi-arrow-repeat"></i>`, không có text label hiển thị. Nút chỉ có `title="Đổi biến thể"` và `aria-label="Đổi biến thể"` (chỉ thấy khi hover hoặc dùng screen reader), nên người dùng nhìn vào dễ không hiểu nút này dùng để làm gì hoặc nhầm với nút "tải lại / đồng bộ" (refresh). Ngoài ra, khi người dùng đổi lựa chọn trong dropdown nhưng quên bấm nút này, thay đổi không được áp dụng và cũng không có phản hồi rõ ràng.

## Severity rationale
Low: không gây lỗi dữ liệu, sai giá hay lỗ hổng bảo mật; là vấn đề UX/khả năng hiểu (discoverability & affordance) trên trang Giỏ hàng. Người dùng có thể lúng túng khi đổi màu/phiên bản sản phẩm hoặc thoát sang thanh toán với biến thể cũ.

## Evidence (`[Verified]`)
- `TaiNgheVN.Web/Views/Cart/Index.cshtml:81-98`:
  - Form `<form asp-controller="Cart" asp-action="ChangeVariant" method="post" ...>`
  - Dropdown `<select name="newVariantId" class="form-select form-select-sm variant-select" aria-label="Chọn biến thể cho @item.ProductName">`
  - Nút submit:
    ```html
    <button type="submit" class="btn btn-secondary btn-sm" title="Đổi biến thể" aria-label="Đổi biến thể">
        <i class="bi bi-arrow-repeat" aria-hidden="true"></i>
    </button>
    ```
- `TaiNgheVN.Web/Views/Cart/Index.cshtml:269-271`: JS đã chặn sự kiện `submit` của form để gọi AJAX `POST /Cart/ChangeVariantJson`, nhưng không lắng nghe sự kiện `change` trên `.variant-select`.
- `TaiNgheVN.Web/Controllers/CartController.cs:385-448`: action `ChangeVariant` (fallback khi không có JS) kiểm tra tồn kho, xóa dòng biến thể cũ, thêm dòng biến thể mới (giữ nguyên số lượng, cập nhật giá và kiểm tra lại coupon session) rồi redirect về `Index`.
- `TaiNgheVN.Web/Controllers/CartController.cs:451-486`: endpoint `ChangeVariantJson` (luồng chính qua JS) trả JSON cập nhật giỏ hàng.

## Expected vs Actual
- **Expected**: Khi đổi biến thể trong giỏ hàng, người dùng hiểu ngay thao tác cần làm — hoặc thay đổi được áp dụng tự động khi chọn giá trị mới ở `<select>` (kèm trạng thái loading/thông báo thành công/lỗi), hoặc nút xác nhận có nhãn chữ rõ ràng (vd. `Áp dụng` / `Cập nhật`).
- **Actual**: Chỉ có nút icon `bi-arrow-repeat` (34×34px) không chữ; không tự submit khi `change` trên `<select>`; dễ gây hiểu nhầm chức năng và bỏ sót thao tác bấm nút.

## Failure scenario & impact
1. User mở `/Cart`, thấy nút icon mũi tên xoay cạnh dropdown biến thể và không rõ nút để làm gì.
2. User chọn màu/phiên bản khác trong dropdown rồi bấm thanh toán ngay mà không bấm nút xác nhận → đơn hàng vẫn giữ biến thể cũ.
3. Trên thiết bị cảm ứng (mobile/tablet) không có hover tooltip (`title="Đổi biến thể"`), user hoàn toàn không thấy giải thích của nút.

## Drift dimension
- UX / Affordance & Discoverability: icon-only button cho thao tác xác nhận form (đặc biệt trên mobile không có hover).
- Interaction efficiency: JS đã dùng `ChangeVariantJson` nhưng vẫn buộc người dùng bấm nút submit icon thủ công thay vì lắng nghe `change`.

## Recommended fix
Chọn 1 trong 2 hướng:
1. **Nhẹ / an toàn nhất**: Đổi nút icon-only thành nút có text rõ ràng (vd. `Áp dụng` hoặc `Đổi`), giữ nguyên form submit hiện tại (không cần thêm JS).
2. **Mượt hơn về UX**: Tự động gọi `ChangeVariantJson` (hoặc submit form) khi sự kiện `change` xảy ra trên `.variant-select`, kèm disabled/spinner trong lúc xử lý và rollback giá trị cũ nếu lỗi tồn kho; bỏ nút icon dư thừa (chỉ giữ `<noscript>` fallback nếu cần).

## Verification steps
1. Mở `/Cart` với sản phẩm có từ 2 biến thể trở lên (desktop + mobile viewport).
2. Xác nhận nhãn thao tác rõ ràng không cần hover (hướng 1) hoặc đổi giá trị dropdown tự cập nhật biến thể/giá/tổng tiền và xử lý lỗi khi hết hàng (hướng 2).
3. Kiểm tra accessibility: focus, `aria-label`, trạng thái lỗi tồn kho hiển thị đúng.

## Links
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
