---
id: ISSUE-ORDER-006
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-17
fixed_commit: 1fc2771
source_files:
  - TaiNgheVN.Web/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Views/Orders/Index.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs
  - TaiNgheVN.Infrastructure/Repositories/Repository.cs
  - TaiNgheVN.Core/Interfaces/IRepository.cs
  - TaiNgheVN.Core/Interfaces/IOrderRepository.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Services/SecurityGuards.cs
tags:
  - audit/order
  - audit/issue
  - dimension/architecture
  - dimension/cross-layer
---

# ISSUE-ORDER-006 — Legacy `/Orders` (non-area) bị hỏng: `OrderRepository.GetAllAsync` là `new` không hiệu lực qua interface; Details redirect gây 404 cho admin; view Details chết với công thức giảm giá sai

## Summary
Cụm controller non-area `Web.Controllers.OrdersController` + `Views/Orders/*` là bản legacy song song với `Areas/Admin/OrdersController`:
1. `OrderRepository.GetAllAsync` khai báo `new` (không `override`), còn `Repository<T>.GetAllAsync` không `virtual`. `OrdersController.Index` gọi qua `IOrderRepository` → dispatch vào `Repository.GetAllAsync` (không `Include(OrderItems/Product)`, không sort). View `Views/Orders/Index.cshtml` đọc `order.OrderItems` → rỗng ("Sản phẩm" trống) và hiển thị `order.Total` (tạm tính chưa giảm/ship) dưới cột "Tổng tiền".
2. `Web.Controllers.OrdersController.Details` redirect sang `Account/OrderDetails`, nơi lọc `o.UserId == user.Id` → Admin/Manager mở đơn của khách qua `/Orders/Details/{id}` nhận **404**; route này lại được `SecurityGuards` ghi chú "mở cho user đã login" (`SecurityGuards.cs:45`).
3. `Views/Orders/Details.cshtml` không bao giờ được render (vì redirect) và chứa công thức giảm giá thủ công `Total * DiscountPercent / 100` / `Total * CouponDiscountPercent / 100` (`8-9`) bỏ qua cap và phí ship → dead code dễ gây hiểu sai.

## Severity rationale
Low: UI chính đã dùng `asp-area="Admin"` (`_AdminLayout.cshtml:59`, `Dashboard/Index.cshtml:251,275`) nên route legacy ít được dùng; không rò dữ liệu (ownership vẫn được giữ ở Account). Tuy nhiên đây là route công khai có role guard, có test `SecurityAuditTests` nhắc `/Orders`, nên hành vi sai là defect thật + nợ kiến trúc.

## Evidence (`[Verified]`)
- `TaiNgheVN.Core/Interfaces/IRepository.cs:11` — `Task<IEnumerable<T>> GetAllAsync();`.
- `TaiNgheVN.Infrastructure/Repositories/Repository.cs:23` — `public async Task<IEnumerable<T>> GetAllAsync() => await _dbSet.ToListAsync();` (non-virtual).
- `TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs:15-20` — `public new async Task<IEnumerable<Order>> GetAllAsync() => ... Include(OrderItems).ThenInclude(Product).OrderByDescending(OrderDate)` — bị che (`new`), không tham gia dispatch của interface.
- `TaiNgheVN.Core/Interfaces/IOrderRepository.cs:5-9` — không khai báo lại `GetAllAsync`, chỉ `GetByIdWithItemsAsync`, `GetByStatusAsync`.
- `TaiNgheVN.Web/Controllers/OrdersController.cs:18-23` — `Index` (`[Authorize(Roles="Admin,Manager")]`) gọi `await _orderRepo.GetAllAsync();` (field kiểu `IOrderRepository`).
- `TaiNgheVN.Web/Views/Orders/Index.cshtml:48-65` — `var items = order.OrderItems?.ToList();` hiển thị `items[0].Product?.Name`, tổng tiền dùng `@order.Total`.
- `TaiNgheVN.Web/Controllers/OrdersController.cs:26-29` — `Details(int id)` redirect `Account/OrderDetails` cho mọi user login; `AccountController.cs:460-464` lọc `o.Id == id && o.UserId == user.Id` → không tìm thấy thì 404.
- `TaiNgheVN.Web/Services/SecurityGuards.cs:45-51` — comment và guard cho `/Orders`, `/Orders/Index` là staff; `/Orders/Details/{id}` để mở cho user login.
- `TaiNgheVN.Web/Views/Orders/Details.cshtml:8-9` — `var memberDiscount = Model.Total * Model.DiscountPercent / 100; var couponDiscount = Model.Total * Model.CouponDiscountPercent / 100;` (bỏ cap `MaxDiscountAmount`/membership cap, bỏ phí ship) và không có action nào render view này (Details luôn redirect).

## Expected vs Actual
- **Expected**: Một trong hai: (a) xóa hẳn controller/view legacy, hoặc (b) sửa `Repository.GetAllAsync` thành `virtual` (hoặc `override` trong `OrderRepository`, hoặc khai báo lại trong `IOrderRepository`) để trả đủ items/sort; `Details` cho Admin xem đơn bất kỳ qua Admin area; view dùng `OrderMath.Effective*` + shipping như các view khác.
- **Actual**: `GetAllAsync` bị bỏ qua qua interface → thiếu items/không sort; `Total` hiển thị sai bản chất; admin vào chi tiết đơn khách bị 404; view Details chết chứa công thức lệch.

## Failure scenario & impact
1. Admin mở `/Orders` (bookmark/tài liệu cũ, role Admin/Manager hợp lệ): danh sách đơn không có tên sản phẩm, cột "Tổng tiền" là tạm tính chưa giảm/ship (ví dụ đơn 1.000.000 giảm còn 900.000 + ship 20.000 → hiển thị 1.000.000).
2. Admin bấm "Chi tiết" trên đơn của khách → `/Orders/Details/{id}` → redirect `/Account/OrderDetails/{id}` → `NotFound()` (404) vì admin không phải chủ đơn.
3. Nếu sau này ai đó render `Views/Orders/Details.cshtml`, tổng giảm giá hiển thị sai do bỏ cap/ship.

## Drift dimension
- **Architecture/SSOT**: 2 bộ controller/view cho cùng màn admin orders; OOP `new` hiding vô hiệu qua interface.
- **Cross-layer (BE data → View)**: view kỳ vọng OrderItems/tổng cuối nhưng repo trả entity thô.
- **Authorization UX**: route cho staff nhưng redirect rơi vào ownership customer.

## Recommended fix
- Xóa `Web.Controllers.OrdersController` + `Views/Orders/*` nếu không còn dùng (kiểm tra test/link), hoặc:
  - `Repository<T>.GetAllAsync` → `virtual` / `OrderRepository.GetAllAsync` → `override` (hoặc bỏ hẳn khỏi interface generic, dùng `GetByIdWithItemsAsync`/query rõ ràng).
  - `OrdersController.Details`: nếu `User.IsInRole("Admin") || User.IsInRole("Manager")` redirect sang `Admin/Orders/Details` hoặc bỏ route.
  - `Views/Orders/Index.cshtml`: dùng `DiscountedTotal` + `OrderMath.Effective*`; xóa `Views/Orders/Details.cshtml` chết.

## Verification steps
1. Đăng nhập Admin, mở `/Orders` → danh sách phải có tên sản phẩm, đúng tổng `DiscountedTotal`, sort mới nhất.
2. Mở `/Orders/Details/{id}` của đơn khách khác → phải xem được chi tiết (Admin) hoặc route bị gỡ; không 404 không mong muốn.
3. Grep `new async Task<IEnumerable<Order>> GetAllAsync` và `Views/Orders/Details.cshtml` → không còn dead/hidden method.

## Links
- [[FLOW-ORDER-03_order-views-and-api]]
- [[FLOW-ORDER-01_checkout-order-finalization]]
- [[01-System-Design-Map]]
- [[00-Audit-Dashboard]]
- Resolved by: [[ISSUE-DB-009_orderrepository-getallasync-hiding]]

> **Resolved by [[ISSUE-DB-009_orderrepository-getallasync-hiding]]** — cùng fix `1fc2771` (wave 7D): `OrderRepository.GetAllAsync` override virtual base + Include/sort tie-break, legacy `OrdersController.Details` redirect staff về Admin area, legacy Index dùng `DiscountedTotal`, xoá dead view; xem `## Fix Verification` trong canonical.
