---
id: BR-ADMIN-07
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Services/AuditLogger.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/AuditLogs/Index.cshtml
  - TaiNgheVN.Core/Entities/AuditLog.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/InventoryController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
tags:
  - audit/admin
  - audit/business-rule
  - area/audit
  - security/audit
---

# BR-ADMIN-07 — Hợp đồng nhật ký kiểm toán (AuditLog)

## Rule statement
Mọi thao tác quản trị nhạy cảm (thay đổi giá/tồn kho/sản phẩm, trạng thái đơn, phiếu nhập, duyệt hoàn trả, và các CRUD quyền/khóa/xóa user, coupon, banner, category, subscriber) phải:
- Ghi một bản `AuditLog` với actor (`UserId`, `UserName`), `Action`, `EntityName`, `EntityId`, `OldValuesJson`/`NewValuesJson`, `Timestamp` UTC, `IpAddress`.
- Ghi **nguyên tử** cùng nghiệp vụ (cùng transaction) hoặc cơ chế bù lỗi; nếu ghi log lỗi không được khiến nghiệp vụ đã commit trả 500 và mất log.
- Truy vấn/xem log phải phân trang an toàn và tìm kiếm đúng mô tả UI.

## Source of truth
- `TaiNgheVN.Web/Services/AuditLogger.cs` — `LogAsync` L18–35 (`SaveChangesAsync` L34), helpers L37–41.
- `TaiNgheVN.Core/Entities/AuditLog.cs` — schema log.
- `TaiNgheVN.Web/Areas/Admin/Controllers/AuditLogsController.cs` L15–32; `Views/AuditLogs/Index.cshtml`.
- Các call-site: `OrdersController.UpdateStatus` L178–180; `ReturnsController` L99–102, L123–124, L137–138; `InventoryController` L84–87, L106–109, L124–125, L137–139; `ProductsController` L453.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/AuditLogs/Index.cshtml` | Hiển thị `Timestamp.ToLocalFromUtc()`, actor, action, entity#id, JSON before/after dạng `<pre>` (Razor encode → an toàn XSS), IP. Phân trang prev/next + số trang. |
| FE | Không có JS đặc biệt | n/a |
| API | Không có API audit | n/a |
| BE | `AuditLogger.LogAsync` L22–34: thêm vào `_db.AuditLogs` **của cùng scoped `AppDbContext`** rồi `await _db.SaveChangesAsync()` | Commit mọi thay đổi đang track; được gọi **sau** khi nghiệp vụ đã `SaveChanges`/`tx.Commit` ở mọi call-site; không try/catch quanh lời gọi. |
| DB | `AppDbContext` AuditLog: index `(EntityName, EntityId)`, index `Timestamp`; `UserId` không FK | Log tách khỏi transaction nghiệp vụ. |

## Consistency verdict
- **[Verified] Nhất quán:** cấu trúc log, UTC timestamp, IP, hiển thị local, HTML encoding an toàn. Các luồng Product update / PurchaseOrder create-import-cancel / Order status / ReturnRequest approve-reject-complete có ghi log.
- **[Verified] Không nguyên tử:** `AuditLogger.cs` L34 tự `SaveChangesAsync`; `OrdersController.cs` L178 SaveChanges → L179 `tx.CommitAsync()` → L180 mới `LogStatusChangeAsync`; `ReturnsController.cs` L99 SaveChanges → L100 tx.Commit → L101 audit; `InventoryController.cs` L106 SaveChanges → L107 tx.Commit → L108 audit. Nếu insert audit lỗi (SQLite busy/lock, disk, serialization) → exception sau commit, request 500 trong khi nghiệp vụ đã lưu → [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]].
- **[Verified] Rủi ro shared DbContext:** vì cùng `_db`, nếu một call-site gọi `LogAsync` khi còn entity dirty khác thì `AuditLogger.SaveChangesAsync` sẽ flush luôn thay đổi nghiệp vụ ngoài ý muốn (hiện các call-site đã SaveChanges trước nên chưa xảy ra, nhưng hợp đồng service ngầm phụ thuộc thứ tự).
- **[Verified] Thiếu coverage:** không có log cho `UsersController` (Create/EditRole/ToggleLock/Delete), `CouponsController` (Create/Edit/Toggle/Delete), `BannersController` (Create/Edit/Delete/ToggleActive), `CategoriesController` (Create/Edit/Delete), `SubscribersController` (Toggle/Delete) — trong khi đây là các thao tác back-office nhạy cảm → [[ISSUE-ADMIN-014_audit-coverage-gaps]].
- **[Verified] Phân trang chưa clamp:** `AuditLogsController.Index` L26 `Skip((page - 1) * size)` không chuẩn hóa `page`; L28–29 ViewBag; view hiển thị `currentPage`/`totalPages` → [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]].
- **[Verified] Tìm kiếm:** `q` lower + so `UserName.ToLower().Contains`, `Action.ToLower().Contains`, nhưng `EntityId == s` so khớp chính xác (không substring) và phân biệt hoa thường cho phần EntityId (s đã lower; EntityId GUID chữ hoa/thường có thể trượt) → ghi trong [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] (cùng endpoint list).

## Gaps/edge cases
- `AuditLogger.LogAsync` serialize object bằng `JsonSerializer` với property names PascalCase mặc định; view hiển thị raw JSON — không chuẩn hóa schema, khó phân tích tự động.
- `UserName` fallback `"system"` nếu không có HttpContext (background/test). `IpAddress` lấy từ `HttpContext.Connection.RemoteIpAddress`; pipeline có cấu hình reverse proxy: `Program.cs:51-56` `Configure<ForwardedHeadersOptions>` bật `XForwardedFor|XForwardedProto` và **clear** `KnownNetworks`/`KnownProxies`, `Program.cs:387` `app.UseForwardedHeaders()` → mọi peer được tin tưởng, `IpAddress` lấy theo `X-Forwarded-For` do client/proxy gửi (có thể bị giả mạo nếu app lộ trực tiếp hoặc proxy không ghi đè header; xem ISSUE-AUTH-003/ISSUE-CART-009). [Verified]
- Log không có cơ chế retention/archival; `AuditLogs` có thể phình vô hạn cùng index `Timestamp`.
- Action không có bảng enum/constant tập trung; UI badge chỉ nhận `Create/Update/Delete`, các action khác (`Approve`, `Reject`, `Import`, `StatusChange`) hiển thị badge xám — chấp nhận được về hiển thị.

## Linked issues
- [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]]
- [[ISSUE-ADMIN-014_audit-coverage-gaps]]
- [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]]

## Evidence
- `AuditLogger.cs` L18–41.
- `AuditLogsController.cs` L15–32; `Views/AuditLogs/Index.cshtml`.
- `OrdersController.cs` L178–180; `ReturnsController.cs` L99–102, 123–124, 137–138; `InventoryController.cs` L84–87, 106–109, 124–125, 137–139; `ProductsController.cs` L453.
- Danh sách controller admin có/không gọi `AuditLogger` (grep toàn bộ `Areas/Admin/Controllers`).
