---
id: ISSUE-CART-003
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 64c8d79
source_files:
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/edge-cases
---

# ISSUE-CART-003 — `MergeSessionCartIntoDb` không clamp số lượng theo tồn kho hiện tại

## Summary
`DbCartService.MergeSessionCartIntoDb` kiểm tra dòng hợp lệ (quantity > 0, product tồn tại, variant thuộc product) nhưng **không so `sessionItem.Quantity` (hoặc tổng sau cộng dồn) với `Product.Stock`/`ProductVariant.Stock`**. Nó cộng dồn bằng `SafeAdd` (chỉ chặn tràn `int.MaxValue`) rồi ghi thẳng vào `UserCartItem.Quantity`. Trong khi đó `CartController.Add/AddJson/UpdateQuantity` đều enforce `quantity ≤ stock`, nên merge là đường vòng duy nhất đưa quantity vượt tồn kho vào DB cart.

## Severity rationale
Low: checkout vẫn kiểm tra lại tồn kho (`CheckoutController.cs:477-494`) và trừ kho atomic (`:275-288`), nên không gây oversell/tiền. Tuy nhiên vi phạm invariant dòng giỏ (`BR-CART-02`), khiến user sau login thấy số lượng vượt kho và bị chặn ở checkout phải sửa tay; nếu sản phẩm hết hàng hoàn toàn, dòng vẫn nằm trong DB cart.

## Evidence (`[Verified]`)
- `DbCartService.cs:116-136` — chỉ lọc product tồn tại + variant hợp lệ; không đụng `Stock`.
- `DbCartService.cs:144-162` — `existing.Quantity = SafeAdd(existing.Quantity, sessionItem.Quantity)` / `Quantity = sessionItem.Quantity`; không so stock.
- `DbCartService.cs:171-176` — `SafeAdd` chỉ cap `int.MaxValue`.
- Đối chiếu: `CartController.cs:190-193,340-347,405-412` (check `(long)existingQty + quantity > stock`), `CartController.cs:221-235` (UpdateQuantity check stock), `AccountController.cs:550-558` (Reorder cap `Math.Min(oi.Quantity, stock)`).
- `AppDbContext.cs:224-248` — không có CHECK constraint cho `Quantity`/stock.

## Expected vs Actual
- **Expected**: Khi merge, mỗi dòng phải bị cap theo tồn kho hiện tại (variant stock hoặc product stock); dòng có stock ≤ 0 bị bỏ qua, hoặc quantity vượt stock được giới hạn về stock; tổng sau cộng dồn cũng phải ≤ stock.
- **Actual**: Quantity session (có thể đã add khi tồn kho cao hơn, hoặc stock sản phẩm giảm sau đó) được copy/cộng nguyên vào DB cart, có thể > stock hiện tại hoặc trỏ tới variant/product stock = 0.

## Failure scenario & impact
1. Khách thêm variant còn stock 5 với quantity 5 (hợp lệ).
2. Trong lúc khách đăng nhập/chưa merge, admin bán offline hoặc đơn khác trừ kho còn 2 (hoặc sản phẩm bị đổi tồn kho).
3. Sau khi fix ISSUE-CART-001, merge đẩy quantity 5 vào `UserCartItem` dù variant chỉ còn 2.
4. Cart page hiển thị 5 (không warning tồn kho); checkout báo "không đủ hàng. Tồn kho: 2", buộc user giảm tay; nếu stock = 0 user phải tự xoá dòng mới đặt tiếp được.

## Drift dimension
- Business logic consistency: invariant `quantity ≤ stock` áp ở controller Add/Update/Reorder nhưng thiếu ở merge.
- Edge cases/data integrity: stock thay đổi giữa lúc add (anonymous) và lúc login/merge.

## Recommended fix
- Trong vòng lặp `validItems` của `MergeSessionCartIntoDb`: load/lookup stock hiện tại (đã có `products` kèm `Variants`), tính `available = sessionItem.VariantId > 0 ? variant.Stock : product.Stock`; bỏ qua nếu `available <= 0`; `qty = Math.Min(sessionItem.Quantity, available)`; với dòng đã có trong DB, `existing.Quantity = Math.Min(SafeAdd(existing.Quantity, qty), available)` (hoặc `SafeAdd` rồi cap).
- Có thể dùng chung helper `ClampToStock` với `CartController`/`Reorder` để tránh lặp rule.
- Test: session quantity 5, variant stock 2 → sau merge DB quantity = 2; stock 0 → không tạo dòng.

## Verification steps
1. Seed product variant stock = 5; ẩn danh add quantity 5.
2. Giảm stock variant còn 2 trong DB.
3. Login (sau khi ISSUE-CART-001 được fix) rồi gọi `/Cart/MiniCartJson` → quantity phải ≤ 2.
4. Lặp lại với stock = 0 → dòng không được merge vào `UserCartItems`.

## Links
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 24) · **fix_commit:** `64c8d79` · **red_commit:** `c8f4da9` · **baseline:** `d3ca73b` (branch `fix/cart-stock-cap`) · **integrator HEAD:** `f354e86`.
- **Root cause:** `DbCartService.MergeSessionCartIntoDb` merge session cart vào DB cart sau login không cap theo stock hiện tại (variant/product stock giảm sau khi thêm giỏ) → giỏ có thể vượt tồn, dòng hết hàng vẫn được merge; `AccountController.Reorder` dùng `Math.Min` riêng.
- **Fix tóm tắt:** `CartPricing` thêm `AvailableStock(product, variantId)` (variant stock nếu `variantId>0`; product stock chỉ khi `!HasVariants`, còn lại 0/missing) + `ClampToStock(requested, available)` (0 nếu ≤0, ngược lại `min`); `DbCartService.MergeSessionCartIntoDb` validate/load products+variants, per line dùng `AvailableStock`/`ClampToStock`, skip dòng cap ≤0, dòng đã tồn tại cap sau `SafeAdd(existing.Quantity, cappedQuantity)` theo available hiện tại, xóa session kể cả khi tất cả bị skip; `AccountController.Reorder` dùng `CartPricing.ClampToStock` (tương đương hành vi cũ vì đã pre-check `Quantity>0/stock>0`); giữ CART-001/002/005/006/DB-015/DB-002.
- **Files changed (4):** `TaiNgheVN.Core/Pricing/CartPricing.cs`, `TaiNgheVN.Web/Services/DbCartService.cs`, `TaiNgheVN.Web/Controllers/AccountController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CART-003_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `c8f4da9` (chỉ thêm test file) — red proof bởi code inspection: baseline merge không cap/skip hết hàng → 5 test fail plausibly; HEAD → 5/5 pass.
  - Targeted `AuditFix_ISSUE_CART_003` (worktree, real SQLite `MigrateAsync`) → Total 5, Passed 5, Failed 0, Skipped 0; related 211/211 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1370, Failed 0, Skipped 0, Total 1370; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 24 (seq 963, HEAD `f354e86`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1387, Failed: 0, Skipped: 0, Total: 1387` (+22 từ batch 23); 25 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 25/25 2 lần ổn định; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 949) · critic-8 PASS (seq 953) · integrator-4 batch wave 24 PASS (seq 963) · coordinator duyệt (seq 965).
- **Residual (non-blocking):** merge cap dùng `AvailableStock` từ product/variant track trong cùng DbContext (nếu stock thay đổi đồng thời giữa load và SaveChanges → race nhỏ, Checkout/Deduct vẫn fail-closed); dòng bị skip không hiển thị thông báo riêng (session cleared; user thấy giỏ còn các dòng hợp lệ); `SafeAdd` tránh overflow int; `Reorder` tương đương logic cũ; test 5 fact real file SQLite; không đổi view/API.
