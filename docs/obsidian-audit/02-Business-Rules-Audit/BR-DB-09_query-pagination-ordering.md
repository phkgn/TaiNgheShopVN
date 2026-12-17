---
id: BR-DB-09
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs
  - TaiNgheVN.Infrastructure/Repositories/Repository.cs
  - TaiNgheVN.Infrastructure/Repositories/ProductRepository.cs
  - TaiNgheVN.Web/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReviewsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
tags:
  - audit/db
  - db/pagination
  - db/query
---

# BR-DB-09 — Truy vấn danh sách phải nạp đủ navigation, sắp xếp deterministic và clamp phân trang

## Rule statement
Repository override phải dùng `override` để dispatch qua interface đúng; mọi danh sách phân trang phải clamp `page >= 1`, có thứ tự deterministic (ít nhất tie-breaker theo Id/timestamp) và nạp đủ navigation mà view dùng (không có lazy loading proxy).

## Source of truth
- `Repository.cs:21-23` (`GetByIdAsync` virtual, `GetAllAsync` non-virtual); `OrderRepository.cs:15-21` (`new GetAllAsync`); `ProductRepository.cs:14-20`.
- Consumer: `TaiNgheVN.Web/Controllers/OrdersController.cs:19-22`, `Views/Orders/Index.cshtml:48-55`.
- Admin list: `Areas/Admin/Controllers/ReviewsController.cs:17-45`, `AuditLogsController.cs:20-30`, `InventoryController.cs:27-40`, `Admin/OrdersController.cs:51-59`, `Controllers/ProductsController.cs:43-47`.

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| `/Orders` (Admin/Manager) hiển thị cột Sản phẩm từ `OrderItems[0].Product.Name` | — | — | Gọi `_orderRepo.GetAllAsync()` qua interface | Dispatch vào `Repository<Order>.GetAllAsync()` (`ToListAsync` không Include/OrderBy) |

Bằng chứng [Verified]:
- `OrderRepository.cs:15` khai báo `public new async Task<IEnumerable<Order>> GetAllAsync()` — không `override`; `Repository.cs:23` không virtual → gọi qua `IOrderRepository` chạy method base, mất `.Include(OrderItems).ThenInclude(Product)` và `.OrderByDescending(OrderDate)`.
- `Program.cs:38` không bật lazy loading proxies; `Order.OrderItems` khởi tạo list rỗng → view `Views/Orders/Index.cshtml:48-55` hiển thị cột sản phẩm trống.
- Pagination: Orders/Products/Users clamp page (`OrdersController.cs:53`, `ProductsController.cs:43-46`), nhưng Reviews/AuditLogs/Inventory dùng `(page-1)*size` không clamp, không `OrderBy` tie-breaker (Reviews chỉ `CreatedDate`, AuditLogs/Inventory theo Id) → hành vi khác nhau khi `?page=0/-1`.

## Consistency verdict
**Không nhất quán** — hiding method làm mất Include/sort ([Verified]); phân trang admin không đồng nhất ([Verified]).

## Gaps/edge cases
- `ProductRepository.GetInStockAsync`/`SearchAsync` include cần thiết, nhưng `OrderRepository.GetByStatusAsync` cũng không được gọi qua interface đúng nếu thêm hiding tương tự (kiểm tra khi refactor).
- `SearchAsync` sort `sale` dùng `SaleEndDate` có thể null và nhiều sản phẩm trùng ngày; thiếu tie-breaker Id → phân trang có thể trùng/sót khi giá trị bằng nhau. [Verified theo code, impact thấp]
- `ProductsController.Index` `pageSize == 0` → `effectivePageSize = int.MaxValue` gọi `SearchAsync` `Take(int.MaxValue)` (`ProductsController.cs:42-47`) — chủ đích "All".

## Linked issues
- [[ISSUE-DB-009_orderrepository-getallasync-hiding]]
- [[ISSUE-DB-020_admin-pagination-unclamped-ordering]]

## Evidence
`OrderRepository.cs:15-21`, `Repository.cs:21-23`, `OrdersController.cs:19-22`, `Views/Orders/Index.cshtml:48-55`, `ReviewsController.cs:30-45`, `AuditLogsController.cs:20-30`, `InventoryController.cs:27-40` — [Verified].
