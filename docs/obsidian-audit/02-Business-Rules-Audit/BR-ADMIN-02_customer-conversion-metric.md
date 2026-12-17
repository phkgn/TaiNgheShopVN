---
id: BR-ADMIN-02
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml
  - TaiNgheVN.Core/Entities/AppUser.cs
tags:
  - audit/admin
  - audit/business-rule
  - area/reporting
---

# BR-ADMIN-02 — Tỷ lệ khách đã mua (conversion) trên Dashboard

## Rule statement
"Khách hàng đã mua / Tổng khách hàng" phải phản ánh khách hàng thực sự phát sinh đơn được tính doanh thu (hoặc đơn hợp lệ), và mẫu số phải là tập khách hàng (không gồm tài khoản nội bộ Admin/Manager, không gồm tài khoản đã khóa nếu không phải khách).

## Source of truth
- `TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs` L62, L104–111, L113–136.
- `TaiNgheVN.Web/Areas/Admin/Views/Dashboard/Index.cshtml` L44 (`BuyingCustomers/TotalCustomers`), L91–93 ("Khách hàng").
- `AppUser : IdentityUser` (`TaiNgheVN.Core/Entities/AppUser.cs`) — không có cờ `IsCustomer`; role lưu ở bảng Identity riêng.

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Dashboard/Index.cshtml` L44, 91 | Hiển thị `BuyingCustomers/TotalCustomers` và `ConversionRate`. |
| FE | Không có tính toán phía client | n/a |
| API | Không có endpoint admin | n/a |
| BE | `DashboardController.Index` L62 `_userManager.Users.Count()`; L104–108 `_db.Orders.Where(o => o.UserId != null).Select(o => o.UserId).Distinct().CountAsync()`; L109–111 tính % | Tử số: mọi UserId từng có đơn bất kể `Status` (gồm `Pending`, `Cancelled`), chỉ loại guest (`UserId == null`). Mẫu số: toàn bộ tài khoản Identity, gồm Admin/Manager/locked. |
| DB | `Orders.UserId` nullable, FK SetNull; `AspNetUserRoles` tách role | Không có ràng buộc/hiểu biết role trong query. |

## Consistency verdict
[Verified] **Không nhất quán với định nghĩa doanh thu ở [[BR-ADMIN-01_revenue-order-metric-definition]]**:
- Khách chỉ có đơn `Cancelled` hoặc `Pending` vẫn được tính "đã mua" → tử số phóng đại.
- Admin/Manager (seed tại `Program.cs` L549–598, role `Admin`/`Manager`) nằm trong `Users.Count()` → mẫu số phóng đại; tỷ lệ có thể bị kéo giảm.
- Khách guest (đơn không `UserId`) không thể có mặt trong tử số dù tạo doanh thu thật.

Chi tiết: [[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]].

## Gaps/edge cases
- `_userManager.Users.Count()` gọi đồng bộ (sync) trong action async (L62) — blocking call nhỏ, không đáng tạo issue riêng.
- `BuyingCustomers` có thể vượt `TotalCustomers`? Không, vì UserId khóa ngoại trỏ AspNetUsers, nên luôn ⊆; nhưng nếu user bị xóa khỏi Identity? `UserManager.DeleteAsync` sẽ set `Orders.UserId = null` (FK SetNull), nên không còn.
- Tỷ lệ làm tròn 1 chữ số (`Math.Round(..., 1)`, L110); view format `0.#`.

## Linked issues
- [[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]]

## Evidence
- `DashboardController.cs` L62, 104–111.
- `Views/Dashboard/Index.cshtml` L44, 91.
- `Program.cs` L549–555, 574–598 (seed roles/admin).
