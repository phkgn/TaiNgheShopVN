---
id: BR-CART-01
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Services/SessionCartService.cs
  - TaiNgheVN.Core/Interfaces/ICartService.cs
  - TaiNgheVN.Core/Entities/UserCart.cs
  - TaiNgheVN.Core/Entities/UserCartItem.cs
  - TaiNgheVN.Core/Models/CartItem.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/ViewComponents/CartViewComponent.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/cart
  - audit/cart/storage
  - dimension/architecture
  - dimension/data-integrity
---

# BR-CART-01 — Một nguồn lưu giỏ hàng: DB cart cho user đã đăng nhập, Session cho khách

## Rule statement
- Mỗi tài khoản có **tối đa 1 `UserCart`** lưu DB (`UserId` unique), dòng giỏ là `UserCartItem` unique theo `(UserCartId, ProductId, VariantId)` và **cho phép nhiều biến thể của cùng sản phẩm**.
- Khách chưa đăng nhập dùng Session key `ShoppingCart` (JSON `List<CartItem>`); user đã đăng nhập chỉ đọc/ghi DB, không dùng session cart.
- Toàn bộ MVC dùng chung một `ICartService` (đăng ký duy nhất `DbCartService`); ViewComponent/MiniCart/Checkout đều đọc qua cùng abstraction.

## Source of truth
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:224-248` — `UserCart.UserId` unique; `UserCartItem (UserCartId, ProductId, VariantId)` unique; FK Product cascade.
- `TaiNgheVN.Infrastructure/Migrations/20261216154458_UpdateUserCartItemUniqueIndex.cs:12-16,60-64` — bỏ index `(UserCartId, ProductId)`, tạo unique `(UserCartId, ProductId, VariantId)`.
- `TaiNgheVN.Web/Program.cs:227-228` — chỉ đăng ký `ICartService → DbCartService` (và concrete `DbCartService`).
- `TaiNgheVN.Web/Services/DbCartService.cs:31-87` — phân nhánh `IsAuthenticated` (DB) / session; `GetDbCart` (198-236) đọc DB; `GetSessionCart` (319-329) đọc Session.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Cart/Index.cshtml:1-217` render `List<CartItem>` từ `_cart`; navbar `CartViewComponent.cs:19-23` gọi `GetItemCount()`; `Views/Checkout/Index.cshtml:62-81` dùng `Model.Items` | [Verified] nhất quán qua `ICartService` |
| FE | `wwwroot/js/site.js:511,555,568,725,762`, `Views/Cart/Index.cshtml:238-258`, `Views/Wishlist/Index.cshtml:60` gọi `/Cart/MiniCartJson|AddJson|UpdateQuantityJson|RemoveJson` — không đọc/ghi Session trực tiếp | [Verified] |
| API | Không có REST cart API (`Controllers/Api/*` chỉ Auth, Locations, Orders, Products) | [Verified] không có contract song song |
| BE | `CartController.cs:14-23` và `CheckoutController.cs:31,47` inject `ICartService`; `CartController` không `[Authorize]` (khách dùng được). `SessionCartService.cs:11-99` tồn tại nhưng **không được đăng ký/test/use** | [Verified] nhưng có class chết song song (`SessionCartService`) dễ gây drift nếu bị đăng ký nhầm |
| DB | Unique `UserCart.UserId` (`AppDbContext.cs:228`) + unique dòng `(UserCartId, ProductId, VariantId)` (`:239`); test `ProductionHardeningTests.cs:124-148` khẳng định nhiều biến thể cùng sản phẩm được phép | [Verified] schema/test mới; nhưng controller lại xoá biến thể khác → [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] |

## Consistency verdict
**Chưa đồng bộ ở 2 điểm.** Nền tảng DB + DI là một nguồn (`DbCartService`) và API/UI đi qua đúng abstraction. Tuy nhiên:
1. `SessionCartService` là implementation thứ hai còn nằm trong code (không đăng ký) nhưng mang semantics cũ (không chặn sản phẩm có biến thể mà thiếu `variantId`, không có `SafeAdd` chống tràn, không merge) — dead code/SSOT noise [Verified].
2. `CartController.RemoveConflictingVariant` (`CartController.cs:119-126`) vẫn áp quy tắc cũ "1 biến thể / sản phẩm", mâu thuẫn unique index mới và test → [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]].

Ngoài ra giá trong `CartItem` khác nguồn giữa khách (session lưu lúc add) và user (tính lại từ DB mỗi lần đọc) → [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]].

## Gaps / edge cases
- [Verified] `DbCartService.GetCart()` được gọi lặp lại trong cùng request (AddJson: `GetCart` → `RemoveConflictingVariant` → `AddItem` → `GetTotal` → `BuildCartSummary`) → nhiều truy vấn DB giống nhau cho user đã đăng nhập; chỉ là hiệu năng, không sai dữ liệu.
- [Verified] `UserCartItem.VariantId` là `int` không FK tới `ProductVariant` (`UserCartItem.cs:16`): nếu biến thể bị xoá, dòng giỏ còn `VariantId` mồ côi; `GetDbCart` rơi về giá gốc (`DbCartService.cs:214-222`) còn checkout báo lỗi biến thể không tồn tại (`CheckoutController.cs:198-199`) → dòng giỏ "kẹt" phải xoá tay.
- [Verified] `SessionCartService` không được test; mọi test/DI chỉ chạm `DbCartService` (`Program.cs:227`, `ProductionHardeningTests.cs:137,396`).
- [Unverified/Assumed] `UserCart` không có concurrency token; hai request ghi cùng cart có thể ghi đè quantity (last-write-wins) — chưa chạy thử race.

## Linked issues
- [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]]
- [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]]

## Evidence
- `AppDbContext.cs:224-248`; migration `20261216154458_UpdateUserCartItemUniqueIndex.cs:12-16,60-64`; `Program.cs:227-228`; `DbCartService.cs:31-87,198-236,319-352`; `SessionCartService.cs:11-99`; `CartController.cs:14-23,115-126`; `ProductionHardeningTests.cs:124-148`.
