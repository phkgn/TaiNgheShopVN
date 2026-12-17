---
id: ISSUE-DB-009
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 1fc2771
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

## Fix Verification
- **Status:** fixed (wave 7D) · **fix_commit:** `1fc2771` · **red_commit:** `e399ed6` · **baseline:** `422ea41` (branch `fix/db-orderrepo`, worktree `fix-db-orderrepo`) · **merge HEAD:** `e6d3e97`.
- **Root cause:** `OrderRepository.GetAllAsync` khai báo `new` che `Repository<T>.GetAllAsync` (base không virtual) → gọi qua `IOrderRepository`/`IRepository<Order>` mất `Include(OrderItems/Product)` và sort; legacy `OrdersController.Details` redirect staff về `Account/OrderDetails` (owner-only) nên staff nhận 404 với đơn người khác; legacy `Orders/Index` hiển thị `Total` thay vì `DiscountedTotal`; `Views/Orders/Details.cshtml` là view chết đã drift.
- **Fix tóm tắt:** `Repository<T>.GetAllAsync` thành `virtual`; `OrderRepository.GetAllAsync` thành `override` (không `new`) + `AsNoTracking` + `Include(OrderItems).ThenInclude(Product)` + `OrderByDescending(OrderDate).ThenByDescending(Id)`; legacy `OrdersController.Details`: Admin/Manager → `RedirectToAction("Details","Orders", new { area = "Admin", id })`, customer → `Account/OrderDetails`; legacy `Orders/Index` view dùng `DiscountedTotal`; xoá file chết `Views/Orders/Details.cshtml`; giữ nguyên `[Authorize]`/roles và các path API/Account.
- **Files changed (6):** `TaiNgheVN.Infrastructure/Repositories/Repository.cs`, `TaiNgheVN.Infrastructure/Repositories/OrderRepository.cs`, `TaiNgheVN.Web/Controllers/OrdersController.cs`, `TaiNgheVN.Web/Views/Orders/Index.cshtml`, `TaiNgheVN.Web/Views/Orders/Details.cshtml` (xoá), `TaiNgheVN.Tests/AuditFix_ISSUE-DB-009_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `e399ed6` (chỉ thêm test file) — red rerun độc lập (export `e399ed6`) → **6 failed / 5 passed** (override virtual, interface dispatch + tie order `[4,5,2,3,1]` vs `[5,4,2,3,1]`, legacy Index items/order, staff redirect Admin+Manager, Index view `DiscountedTotal`, dead view removal; 5 pass characterization); HEAD → 11/11 pass.
  - Targeted `AuditFix_ISSUE_DB_009` (worktree) → Total 11, Passed 11, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 543, Failed 0, Skipped 0, Total 543; build 0 warnings/0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning `Edit.cshtml:147`); `has-pending-model-changes` EXIT 0; không migration/model change.
  - Integrator wave 7D (seq 400, HEAD `e6d3e97`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 566, Failed: 0, Skipped: 0, Total: 566` (+34 từ wave 7C); 17 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 6 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 383) · critic-8 PASS (seq 390) · integrator-4 wave 7D PASS (seq 400) · coordinator duyệt (seq 401).
- **Alias resolved:** [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] (cùng fix `1fc2771`).
- **Residual (non-blocking):** legacy `/Orders` Index vẫn unpaginated/unbounded ([[ISSUE-DB-020_admin-pagination-unclamped-ordering]] out of scope); staff redirect verify qua route values/attribute + inspection, không full HTTP URL generation/Razor render; legacy Index view vẫn dùng layout account-page (pre-existing); `AsNoTracking` là thay đổi nhẹ cho consumer tương lai muốn mutate (hiện chỉ legacy Index đọc); một số Admin view link tới Orders Details không có `asp-area` (`Areas/Admin/Views/Returns/Details.cshtml:78`, `Returns/Index.cshtml:98`) nên đi qua legacy redirect (vẫn hoạt động, thêm 1 hop); view/deleted-file test dùng filesystem/text check + build Razor compile; issue premise được critic đính chính: `ViaInterface` trên baseline chỉ fail tie-ordering (không phải interface dispatch) nhưng fix vẫn đóng các defect thực (non-virtual/new contract, tie-break, staff redirect, Total vs DiscountedTotal, dead view).
