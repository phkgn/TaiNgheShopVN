---
id: BR-DB-07
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Core/Entities/Coupon.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
tags:
  - audit/db
  - db/counter
  - db/integrity
---

# BR-DB-07 — Counter dẫn xuất (`Coupon.TimesUsed`, `AppUser.MembershipPoints`) phải khớp nguồn và cập nhật atomic

## Rule statement
`Coupon.TimesUsed` phải phản ánh số đơn thực sử dụng mã (trừ đơn hủy theo quy ước); `AppUser.MembershipPoints` phải bằng tổng điểm các đơn `Delivered` trừ điểm thu hồi RMA. Cập nhật counter phải atomic (conditional update hoặc concurrency token) để không mất lượt/điểm khi request đồng thời.

## Source of truth
- `Coupon.cs:28, 38-41` (`TimesUsed`, `IsValid`).
- `CheckoutController.cs:291-320` (increment conditional trong tx); `Admin/OrdersController.cs:140-154` (decrement khi cancel); `AccountController.cs:512-514` (decrement conditional).
- `Admin/OrdersController.cs:157-164` (cộng điểm khi Delivered); `Admin/ReturnsController.cs:89-96` (trừ điểm khi duyệt RMA).

## Cross-layer matrix
| UI | FE | API | BE | DB |
| :-- | :-- | :-- | :-- | :-- |
| Cart hiển thị mã còn lượt (`CartController.cs:63-67`); Admin Coupons hiển thị TimesUsed | — | API trả `PointsEarned`/điểm user | Checkout conditional +1 [Verified]; Delivered/Return read-modify-write điểm [Verified] | Không có cột reconcile/audit; live DB `TimesUsed` lệch Orders |

Bằng chứng:
- Live `TaiNgheVN.Web/TaiNgheVN.db`: `NEWBIE5` TimesUsed 26 nhưng chỉ 3 Orders dùng mã; `AUDIO15` 13 vs 1; `GAMING10` 12 vs 5; `COMBO20` 6 vs 2; `WELCOME10` 10 vs 10 tổng (8 chưa hủy); `KHANGVIPPRO` 1 vs 2. Không có job/log đối soát.
- `DemoDataSeeder.EnsureCouponsAsync` hardcode `Used: 12,7,4,23` (`DemoDataSeeder.cs:996-1002, 1014`) tách rời `EnsureOrdersAsync` chọn coupon ngẫu nhiên (`:358-390`).
- Điểm: `buyer.MembershipPoints += order.PointsEarned` (`Admin/OrdersController.cs:161-163`) và `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke)` (`Admin/ReturnsController.cs:94-95`) là read-modify-write trên tracked entity, không tăng `ConcurrencyStamp`, không `ExecuteUpdate` atomic.

## Consistency verdict
**Không nhất quán** — increment coupon atomic nhưng counter đã drift thực tế; điểm có race lost-update ([Verified]).

## Gaps/edge cases
- `TimesUsed` chỉ giảm khi hủy nếu >0 (`WHERE TimesUsed > 0`), nên chuỗi tăng/giảm không tự phục hồi khi seed sai.
- Hai đơn `Delivered` đồng thời cho cùng buyer: cả hai đọc cùng `MembershipPoints`, ghi đè nhau → mất điểm ([ISSUE-DB-017_membership-points-lost-update]).
- Trả hàng khi `MembershipPoints` đã thấp hơn `revoke` clamp 0 → không âm nhưng cũng không ghi nợ.

## Linked issues
- [[ISSUE-DB-017_membership-points-lost-update]]
- [[ISSUE-DB-018_coupon-timesused-counter-drift]]

## Evidence
`CheckoutController.cs:291-320`, `Admin/OrdersController.cs:140-164`, `Admin/ReturnsController.cs:89-96`, `AccountController.cs:512-514`, `DemoDataSeeder.cs:358-390, 996-1021`, live DB query bảng `Coupons`/`Orders` — [Verified].
