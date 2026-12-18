---
id: ISSUE-CART-004
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: ab2e10c
source_files:
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs
  - TaiNgheVN.Tests/ProductionHardeningTests.cs
tags:
  - audit/cart
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
  - dimension/architecture
---

# ISSUE-CART-004 — `CartController.RemoveConflictingVariant` xoá biến thể khác cùng sản phẩm, mâu thuẫn schema unique mới và test multi-variant

## Summary
DB/schema và test mới cho phép nhiều biến thể của cùng một sản phẩm nằm chung giỏ: unique index `UserCartItems` là `(UserCartId, ProductId, VariantId)` (`AppDbContext.cs:239`, migration `20261216154458`), test `ProductionHardeningTests.cs:124-148` khẳng định thêm variant 1 và variant 2 của cùng product cho ra 2 dòng. Nhưng `CartController` vẫn gọi `RemoveConflictingVariant(productId, variantId)` sau khi check tồn kho ở `AddJson` (`:195`), `Add` (`:348`), `BuyNow` (`:413`); hàm này (`:119-126`) tìm dòng cùng `ProductId` với `VariantId != variantId` và gọi `_cart.RemoveItem(productId, conflict.VariantId)` → **âm thầm xoá biến thể khác** trước khi thêm biến thể mới. Comment `:115-117` vẫn nói unique `(UserId, ProductId)` đã lỗi thời. Hệ quả: user đã đăng nhập (và cả khách) không thể giữ 2 biến thể cùng sản phẩm trong giỏ qua UI; thêm biến thể thứ hai làm mất dòng đầu không cảnh báo; nếu bằng cách nào đó có >2 dòng cùng product, chỉ dòng đầu tiên bị xoá (`FirstOrDefault`) → trạng thái nửa vời.

## Severity rationale
Medium: mất dữ liệu giỏ của khách (dòng biến thể đã chọn bị xoá im lặng khi thêm biến thể khác), mâu thuẫn trực tiếp giữa tầng controller và schema/test; không gây oversell hay mất tiền vì các biến thể vẫn hợp lệ riêng lẻ. Ảnh hưởng trải nghiệm mua hàng (đặt nhầm số lượng/màu) và làm test/schema trở thành tài liệu sai lệch.

## Evidence (`[Verified]`)
- `CartController.cs:115-126` — comment "unique (UserId, ProductId) constraint, so a product can only sit in the cart with one variant at a time" + hàm `RemoveConflictingVariant` xoá mọi dòng `ProductId == productId && VariantId != variantId` (thực tế `FirstOrDefault` nên chỉ xoá 1).
- `CartController.cs:194-196` — `RemoveConflictingVariant(productId, variantId)` ngay trước `_cart.AddItem(...)` trong `AddJson`.
- `CartController.cs:348-350` — tương tự trong `Add`; `CartController.cs:413-415` — trong `BuyNow`.
- `AppDbContext.cs:239` — `e.HasIndex(ci => new { ci.UserCartId, ci.ProductId, ci.VariantId }).IsUnique();`.
- `20261216154458_UpdateUserCartItemUniqueIndex.cs:14-16,60-64` — drop `(UserCartId, ProductId)`, create unique 3 cột.
- `ProductionHardeningTests.cs:124-148` — `DbCartService_AllowsMultipleVariantsOfSameProductInCart`: thêm variant 1, variant 2, variant 1 lần nữa → mong đợi 2 dòng quantity 2 mỗi dòng.
- `Views/Cart/Index.cshtml:65-85` — UI cho phép đổi từng biến thể (`ChangeVariant` không gọi `RemoveConflictingVariant`), ngầm định nhiều variant có thể tồn tại.

## Expected vs Actual
- **Expected**: Giỏ có thể chứa nhiều biến thể của cùng sản phẩm (theo schema + test); thêm biến thể mới chỉ thêm/cộng dòng đó, không đụng các biến thể khác.
- **Actual**: Thêm biến thể mới qua `Add/AddJson/BuyNow` xoá một biến thể khác cùng sản phẩm; API trả "Đã thêm vào giỏ hàng" không nêu việc mất dòng cũ.

## Failure scenario & impact
1. User có Sony WH-1000XM5 (Đen) quantity 1 trong giỏ.
2. User thêm Sony WH-1000XM5 (Bạc) quantity 1 qua `/Cart/AddJson` hoặc nút BuyNow.
3. `RemoveConflictingVariant` xoá dòng Đen (`CartController.cs:121-125`), sau đó thêm dòng Bạc → giỏ chỉ còn Bạc.
4. User tưởng đã có cả hai màu, thanh toán thiếu 1 sản phẩm; không có cảnh báo.
5. Nếu DB có sẵn 2 biến thể (seed/test/reorder), lần add tiếp theo chỉ xoá dòng đầu tiên, để lại các dòng khác → hành vi không nhất quán.

## Drift dimension
- Cross-layer contract: controller giả định schema cũ, DB/migration/test dùng schema mới.
- Business logic consistency: rule multi-variant bị phá ở một nhánh action.
- Architecture/SSOT: comment + helper lỗi thời chưa được cập nhật khi migration đổi index.

## Recommended fix
- Xoá `RemoveConflictingVariant` và 3 call site (`:195,348,413`); cập nhật comment `:115-118`. Việc chống trùng dòng đã do `DbCartService.AddItem` cộng dồn theo `(ProductId, VariantId)` dựa unique index 3 cột.
- Kiểm tra `ChangeVariant(Json)` vẫn ổn với multi-variant (chuyển sang variant đã có trong giỏ → `_cart.AddItem` cộng dồn; hiện đã cộng dồn qua unique key; lưu ý không xoá nhầm dòng mới).
- Bổ sung test controller-level: thêm variant A rồi variant B → `GetCart()` có cả hai dòng.

## Verification steps
1. Đăng nhập user test; POST `/Cart/AddJson?productId=1&variantId=1&quantity=1` → success.
2. POST `/Cart/AddJson?productId=1&variantId=2&quantity=1` → success.
3. GET `/Cart/MiniCartJson` → `items.length == 2` (trước fix: 1); GET `/Cart` UI hiển thị cả 2 biến thể.
4. Chạy suite `ProductionHardeningTests` (test `DbCartService_AllowsMultipleVariantsOfSameProductInCart` vẫn xanh) và thêm test qua `CartController`.

## Links
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[BR-CART-01_cart-storage-single-source]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 9) · **fix_commit:** `ab2e10c` · **red_commit:** `e949873` · **baseline:** `1964904` (branch `fix/cart-variant`, worktree `fix-cart-variant`) · **merge HEAD:** `e81a3ea`.
- **Root cause:** `CartController` gọi `RemoveConflictingVariant` trong `AddJson`/`Add`/`BuyNow` để xóa variant khác cùng sản phẩm → mâu thuẫn schema pair-key `(ProductId, VariantId)` + unique index 3 cột `(UserCartId, ProductId, VariantId)` của migration `20261216154458`, không cho phép nhiều variant cùng sản phẩm trong giỏ.
- **Fix tóm tắt:** xóa hoàn toàn helper `RemoveConflictingVariant` và 3 call site (`AddJson`, `Add`, `BuyNow`); mọi thao tác giỏ định danh line theo cặp `(ProductId, VariantId)`; stock check so `existingQty` của đúng cặp với stock variant (fallback `product.Stock` cho non-variant); `_cart.AddItem` chỉ cộng dồn cùng cặp, không bao giờ xóa sibling; `ChangeVariant`/`ChangeVariantJson` đã pair-keyed (remove old pair + add new pair, merge khi variant đích đã có trong giỏ); `DbCartService`/`SessionCartService`/login merge/`CheckoutController` price/deduct đã pair-keyed; giữ unique index 3 cột + coupon revalidate + auth/antiforgery, không đổi migration/model/view/JS (view/JS đã post `variantId`).
- **Files changed (2):** `TaiNgheVN.Web/Controllers/CartController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CART-004_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `e949873` (chỉ thêm test file) — red rerun độc lập seq 468 (export `e949873`) → **7/7 targeted tests fail** trên baseline (baseline xóa sibling variant → còn 1 line thay vì 2; stock-exceeded xóa sibling; form/BuyNow/anonymous drop sibling); HEAD → 7/7 pass.
  - Targeted `AuditFix_ISSUE_CART_004` (worktree, real SQLite in-memory `Migrate()`, real DbCartService/CartController) → Total 7, Passed 7, Failed 0, Skipped 0; regression `Cart|Checkout|ProductionHardening` → 27/27 pass.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 627, Failed 0, Skipped 0, Total 627; `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 9 (seq 482, HEAD `e81a3ea`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 673, Failed: 0, Skipped: 0, Total: 673` (+53 từ wave 8); 18 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 7 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 463) · critic-8 PASS (seq 468) · integrator-4 wave 9 PASS (seq 482) · coordinator duyệt (seq 483).
- **Alias resolved:** [[ISSUE-DB-014_cart-variant-conflict-drift]] (cùng fix `ab2e10c`).
- **Residual (non-blocking):** `ChangeVariant` (form) merge vào variant đã có dùng cùng logic pair-key như `ChangeVariantJson` nhưng không được test trực tiếp (non-JSON); dropdown variant của line vẫn list tất cả variants của product (nếu 2 variant đã trong giỏ, chọn variant đã có sẽ merge quantity by design); test phụ thuộc migration seed (`Product 1` variants 1/2) — nhất quán với cart/DB tests hiện hữu + DB-011 Migrate guard; view/checkout không render browser test (dựa Razor loop + MiniCartJson assertion); guest session coverage test `AddJson` (Add/BuyNow/ChangeVariant session dùng chung pair-keyed `ICartService` chưa assert riêng); chưa có concurrency test 2 lần thêm variant khác nhau đồng thời vào cùng authenticated cart (unique index pair chặn duplicate line); `ChangeVariant` sang variant đã tồn tại vẫn gọi RemoveItem rồi AddItem hai SaveChanges riêng (non-transactional pre-existing, không do fix).
