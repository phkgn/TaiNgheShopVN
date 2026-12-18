---
id: ISSUE-CART-005
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: f6632d1
source_files:
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Core/Models/CartItem.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/cross-layer
  - dimension/state-sync
---

# ISSUE-CART-005 — Giỏ khách (session) lưu `UnitPrice` lúc add, hiển thị/coupon dùng giá cũ còn checkout tính lại giá DB

## Summary
Với khách chưa đăng nhập, `DbCartService.AddItemSession` lưu `UnitPrice` do `CartController` tính tại thời điểm add (`DbCartService.cs:343-352`). `GetSessionCart` trả nguyên `UnitPrice` đó, nên `GetTotal()`, `MiniCartJson`, trang `/Cart` và `RevalidateSessionCouponAsync(_cart.GetTotal())` đều dùng **giá cũ trong session**. Ngược lại, user đã đăng nhập có `GetDbCart()` tính lại giá từ `Product.CurrentPrice`/`Variant` mỗi lần đọc (`:212-235`), và `CheckoutController.PriceCartAsync` (chạy cho mọi user khi đặt hàng) **luôn tính lại từ DB** (`CheckoutController.cs:186-220`). Hệ quả: giá/tổng tiền ở trang giỏ (và điều kiện đơn tối thiểu của coupon) của khách lệch với tổng thực tế ở checkout khi giá/sale thay đổi giữa lúc add và lúc đặt; khách thấy tổng khác đột ngột, coupon có thể bị áp rồi bị loại.

## Severity rationale
Medium: không gây tính sai tiền khi tạo đơn (checkout luôn reprice DB — đúng về an toàn), nhưng gây lệch giá hiển thị/quote và coupon validation giữa cart ↔ checkout cho toàn bộ khách vãng lai; UI khách và user đăng nhập hành xử khác nhau trên cùng thao tác. Ảnh hưởng conversion/tin cậy và thông báo coupon sai.

## Evidence (`[Verified]`)
- `DbCartService.cs:326-356` — `AddItemSession` ghi `UnitPrice = unitPrice` (tham số do controller tính); không lưu timestamp giá.
- `DbCartService.cs:319-329` — `GetSessionCart` deserialize nguyên `CartItem` (kèm `UnitPrice`).
- `CartController.cs:32-33,80-81` — `_cart.GetTotal()` dùng giá session; `CartController.cs:132-156` — `RevalidateSessionCouponAsync` so `cartTotal >= coupon.MinOrderAmount` và set `CouponDiscount` theo tổng session.
- `CartController.cs:259-278,591-640` — `ApplyCoupon(Json)` kiểm tra `MinOrderAmount` theo `_cart.GetTotal()` session.
- `DbCartService.cs:212-235` — nhánh authenticated tính `effectivePrice` từ DB (`CurrentPrice` / variant PriceType).
- `CheckoutController.cs:186-220` — `PriceCartAsync` tính lại giá từ DB cho mọi dòng trước khi tạo đơn; `CheckoutController.cs:101-125` — `Index` dùng `validCoupon` theo `subtotal` từ `GetCart()` (authenticated = DB).
- `CartItem.cs:12` — `UnitPrice` là dữ liệu snapshot, không có cơ chế refresh cho session.

## Expected vs Actual
- **Expected**: Tổng tiền/điều kiện coupon trên giỏ khách phản ánh giá hiện tại (cùng nguồn với checkout), hoặc khi giá đổi phải báo/refresh trước khi đặt; hành vi khách và user đăng nhập giống nhau.
- **Actual**: Giỏ khách giữ giá tại thời điểm add (có thể là giá sale đã hết hạn hoặc giá gốc cũ); coupon có thể pass `MinOrderAmount` trên giỏ nhưng fail khi checkout, hoặc ngược lại (giá tăng làm subtotal vượt ngưỡng → coupon lẽ ra hợp lệ lại bị từ chối).

## Failure scenario & impact
1. Khách thêm sản phẩm khi đang sale 8.490.000₫ (giá gốc 9.990.000₫) → session lưu 8.490.000₫.
2. Sale kết thúc (hoặc admin đổi giá/sale) trước khi khách bấm thanh toán; khách chưa đăng nhập nên `/Cart` vẫn hiển thị 8.490.000₫ và coupon `MinOrder=...` được chấp nhận theo tổng cũ.
3. Khách đăng nhập (nếu ISSUE-CART-001 còn thì mất giỏ; nếu đã fix) → checkout `PriceCartAsync` ra 9.990.000₫; tổng đổi, coupon có thể bị `ResolveCouponAsync` từ chối vì subtotal thay đổi hoặc `ModelState` báo "Mã giảm giá..." → khách bất ngờ.
4. Ngược lại sale bắt đầu sau khi add: giỏ khách cao hơn checkout → khách tưởng phải trả nhiều hơn.

## Drift dimension
- Business logic consistency: 2 nhánh của cùng `ICartService` dùng 2 nguồn giá khác nhau (session snapshot vs DB live).
- Cross-layer (UI/FE/BE): số tiền hiển thị ở `/Cart` + `MiniCartJson` + coupon check không khớp số tiền BE dùng lúc tạo đơn.
- State sync: `Session` không có invalidation khi product/giá đổi.

## Recommended fix
- Thống nhất nguồn giá: `GetCart()` cho session cũng nên re-read giá hiện tại của `Product/Variant` từ DB (batch query theo danh sách ProductId/VariantId), giữ session chỉ để lưu `(ProductId, VariantId, Quantity)` thay vì `UnitPrice`/tên/ảnh; hoặc tối thiểu tính lại giá trong `CartController.Index`, `MiniCartJson`, `BuildCartSummary` và coupon revalidate.
- Cùng helper tính giá `ResolveUnitPrice(Product, VariantId)` dùng chung `CartController`, `DbCartService.GetDbCart`, `CheckoutController.PriceCartAsync`, `AccountController.Reorder` để tránh lặp.
- Test: đổi giá/sale sau khi khách add → `/Cart/MiniCartJson` và `SummaryJson` phản ánh giá mới; coupon MinOrder được đánh giá trên giá mới.

## Verification steps
1. Ẩn danh add sản phẩm có sale; ghi lại `subtotal`/`grandTotal` từ `/Cart/MiniCartJson`.
2. Đổi `SalePrice/SaleEndDate` (hoặc `Price`) trong DB để giá hiện tại khác.
3. Gọi lại `/Cart/MiniCartJson` → trước fix vẫn giá cũ; sau fix phải bằng giá DB.
4. Đăng nhập (sau fix ISSUE-CART-001) và so `/Checkout/SummaryJson` với `/Cart/MiniCartJson`: `subtotal` phải khớp.

## Links
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[BR-CART-01_cart-storage-single-source]]
- [[BR-CART-07_checkout-entry-preconditions]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `f6632d1` · **red_commit:** `00f28da` · **baseline:** `00cfc9e` (branch `fix/cart-stale`) · **integrator HEAD:** `33939b9`.
- **Root cause:** `AddItemSession` lưu snapshot `UnitPrice/name/image` và `GetSessionCart` trả nguyên snapshot → giỏ anonymous hiển thị/`GetTotal`/`MiniCartJson`/Cart page/ApplyCoupon/Revalidate dùng giá lúc thêm, còn DB cart/Checkout lại reprice live → tổng tiền lệch giữa giỏ và checkout khi giá sản phẩm/variant đổi.
- **Fix tóm tắt:** thêm `CartPricing` (Core/Pricing) SSOT: `ResolveUnitPrice` (product `CurrentPrice` cho base/no variant; variant `PriceType base/extra/fixed` qua `Product.GetVariantEffectivePrice`), `Resolve` xử lý missing product/variant, product có variant yêu cầu variant, giá ≤0, trả live `Name/VariantInfo/ImageUrl/UnitPrice/Available`; `DbCartService` session giờ chỉ lưu identifier + quantity (`LoadRawSessionCart` cho mutation/merge), `GetSessionCart` batch `AsNoTracking` Include Variants + resolve live, `GetDbCart` cũng Resolve; `CartController` Add/Update/ChangeVariant dùng helper + shared resolver; `CheckoutController.PriceCartAsync` dùng batch product query + `CartPricing.Resolve`; `AccountController.Reorder` dùng `ResolveUnitPrice`; `CheckoutController`/`AccountController`/`DbCartService`/`CartController` hợp nhất; giữ DB-002/CART-001/002/004.
- **Files changed (6):** `TaiNgheVN.Core/Pricing/CartPricing.cs` (mới), `TaiNgheVN.Web/Services/DbCartService.cs`, `TaiNgheVN.Web/Controllers/CartController.cs`, `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CART-005_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `00f28da` (chỉ thêm test file) — red proof bởi code inspection: baseline session snapshot stale; HEAD → 5/5 pass.
  - Targeted `AuditFix_ISSUE_CART_005` (worktree, real SQLite `MigrateAsync`) → Total 5, Passed 5, Failed 0, Skipped 0; related 166/166 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1036, Failed 0, Skipped 0, Total 1036; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 762) · critic-7 PASS (seq 766) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** session cart persist identifier + qty (không snapshot tên/ảnh) nên mỗi lần load phải join DB products/variants (vài query, bounded bởi cart size); nếu sản phẩm bị xóa/giá ≤0 thì `Resolve` trả line unavailable (cần UI hiển thị phù hợp); variant product base line (variantId 0) bị reject như DB-002/Checkout; preview coupon/`RevalidateSessionCouponAsync` giờ dùng live price (có thể thay đổi discount khi giá đổi); DB cart cũng Resolve mỗi lần đọc (trước đây snapshot? — hành vi mong muốn, performance ~product batch); `CartPricing` ở Core dùng `Product` computed props, test 5 fact.
