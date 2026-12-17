---
id: ISSUE-DB-009
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs
  - TaiNgheVN.Infrastructure/Repositories/Repository.cs
  - TaiNgheVN.Core/Interfaces/IOrderRepository.cs
  - TaiNgheVN.Web/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Views/Orders/Index.cshtml
tags:
  - audit/db
  - db/query
  - db/contract
---

# ISSUE-DB-009 — `OrderRepository.GetAllAsync` dùng `new` thay vì `override` → gọi qua interface mất Include/sort

## Summary
`OrderRepository` khai báo `public new async Task<IEnumerable<Order>> GetAllAsync()` với `.Include(OrderItems).ThenInclude(Product)` và `OrderByDescending(OrderDate)`. Base `Repository<T>.GetAllAsync` không virtual và method bị hide (không override), nên gọi qua `IOrderRepository` sẽ dispatch vào base: chỉ `ToListAsync()`, không Include, không sort.

## Severity rationale
Medium: màn hình `/Orders` của Admin/Manager hiển thị cột sản phẩm trống và thứ tự không xác định; không sai dữ liệu ghi nhưng sai contract đọc và gây hiểu nhầm vận hành.

## Evidence
- `TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs:15-21`: `public new async Task<IEnumerable<Order>> GetAllAsync()` — [Verified].
- `TaiNgheVN.Infrastructure/Repositories/Repository.cs:23`: `public async Task<IEnumerable<T>> GetAllAsync() => await _dbSet.ToListAsync();` không virtual — [Verified].
- `IOrderRepository : IRepository<Order>` kế thừa `GetAllAsync` từ `IRepository<T>`; `OrderRepository` không override nên interface map base — [Verified theo C# dispatch].
- Consumer: `TaiNgheVN.Web/Controllers/OrdersController.cs:21` `var orders = await _orderRepo.GetAllAsync();` — [Verified].
- View: `TaiNgheVN.Web/Views/Orders/Index.cshtml:48-55` đọc `order.OrderItems?.ToList()` và `items[0].Product?.Name`; `Program.cs:38` không dùng lazy loading proxies — [Verified].
- Entity `Order.OrderItems` khởi tạo `new List<OrderItem>()` (`Order.cs`) nên không null mà rỗng → cột sản phẩm luôn trống — [Verified].

## Expected vs Actual
- Expected: danh sách đơn admin có OrderItems + Product, sắp xếp mới nhất trước như method `OrderRepository` dự định.
- Actual: gọi qua interface chạy base method; `OrderItems` rỗng trong view; thứ tự phụ thuộc DB (thường theo Id tăng dần).

## Failure scenario & impact
Admin vào `/Orders`: mọi dòng cột "Sản phẩm" trống; "Ngày đặt" vẫn có nhưng danh sách không mới nhất trước (khác các màn Admin/Orders khác dùng `OrderByDescending(OrderDate)`). Nếu code khác dựa vào `IOrderRepository.GetAllAsync` để tính toán sẽ thấy OrderItems rỗng → sai tổng/không hiển thị.

## Drift dimension
Architecture/SSOT/state sync + Cross-layer contract (repository vs consumer).

## Recommended fix
- Đưa `GetAllAsync` vào `virtual` ở `Repository<T>` và `override` ở `OrderRepository` (hoặc thêm method `GetAllWithItemsAsync` vào `IOrderRepository` và đổi consumer gọi đúng method).
- Thêm projection/AsNoTracking rõ ràng và tie-breaker `ThenByDescending(o => o.Id)`.
- Test repository qua interface `IOrderRepository` để bắt lỗi hide.

## Verification steps
1. Unit/integration test: resolve `IOrderRepository`, gọi `GetAllAsync()`, assert `OrderItems` có item và `Product` được nạp, sắp xếp giảm dần theo OrderDate.
2. Chạy web, seed 2 order có item, vào `/Orders` với role Admin → cột sản phẩm hiển thị tên và thứ tự mới nhất trước.

## Links
- Source rule: [[BR-DB-09_query-pagination-ordering]]
- Liên quan: [[ISSUE-DB-020_admin-pagination-unclamped-ordering]]
