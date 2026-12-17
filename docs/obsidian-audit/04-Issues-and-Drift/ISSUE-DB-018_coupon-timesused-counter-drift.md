---
id: ISSUE-DB-018
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Core/Entities/Coupon.cs
tags:
  - audit/db
  - db/counter
  - db/seed
  - db/coupon
---

# ISSUE-DB-018 — `Coupon.TimesUsed` không đối soát được với Orders; seed hardcode gây lệch thực tế

## Summary
`TimesUsed` là counter denormalized, tăng có điều kiện khi checkout, giảm khi hủy đơn (nếu >0), nhưng không có cơ chế reconcile với Orders và seed demo hardcode `TimesUsed`. DB thực cho thấy nhiều mã lệch lớn so với số đơn thực dùng mã, làm `IsValid`/MaxUsage và hiển thị admin sai.

## Severity rationale
Medium: ảnh hưởng điều kiện áp coupon (chặn sớm/muộn sai), báo cáo marketing sai; không gây crash; checkout increment đã atomic nên không phải lỗi tranh chấp chính.

## Evidence
- `DemoDataSeeder.cs:991-1021` `EnsureCouponsAsync` hardcode `Used: AUDIO15=12, GAMING10=7, COMBO20=4, NEWBIE5=23` (`:998-1001`), gán `TimesUsed = plan.Used` (`:1014`); không liên quan số đơn demo thực dùng coupon (`EnsureOrdersAsync.cs:358-390` random).
- `CheckoutController.cs:291-320` tăng atomic trong transaction (`ExecuteUpdate` điều kiện `TimesUsed < MaxUsage`); `Admin/OrdersController.cs:140-154` và `AccountController.cs:512-514` giảm khi hủy — [Verified].
- Live `TaiNgheVN.Web/TaiNgheVN.db` (nguồn): `NEWBIE5` TimesUsed=26 vs 3 Orders dùng mã; `AUDIO15` 13 vs 1; `GAMING10` 12 vs 5; `COMBO20` 6 vs 2; `WELCOME10` 10 vs 10 tổng đơn (8 chưa hủy); `KHANGVIPPRO` 1 vs 2 đơn — [Verified].
- `Coupon.IsValid` dựa `TimesUsed < MaxUsage` (`Coupon.cs:38-41`); không có bảng lịch sử dùng coupon/unique theo Order — [Verified].
- Không có job/endpoint reconcile; `Admin/CouponsController.Toggle/Edit` giữ nguyên `TimesUsed` (`CouponsController.cs` Edit copy `existing.TimesUsed`).

## Expected vs Actual
- Expected: `TimesUsed` = số đơn (không hủy) đã dùng mã, với lịch sử/triggers đối soát; seed demo dùng đúng số sinh ra từ orders demo.
- Actual: counter lệch không giải thích được; seed hardcode độc lập; giảm khi hủy chỉ khi `TimesUsed>0` nên không tự sửa.

## Failure scenario & impact
Mã NEWBIE5 (MaxUsage=0 vô hạn nên ít ảnh hưởng) nhưng với mã giới hạn như AUDIO15 (MaxUsage=100, TimesUsed=13 dù chỉ 1 đơn): nếu seed/admin đặt TimesUsed cao gần MaxUsage, hệ thống chặn coupon sai dù chưa dùng thật; ngược lại nếu TimesUsed thấp hơn thực tế, khách dùng vượt MaxUsage. Báo cáo `CouponsController.ExportCsv` xuất TimesUsed sai cho marketing.

## Drift dimension
Business logic consistency + Edge cases/data integrity (counter reconciliation) + Seed.

## Recommended fix
- Chọn nguồn chuẩn: tính usage từ `Orders` (không hủy, CouponCode normalized) hoặc lưu bảng `CouponRedemptions(OrderId, CouponId)` unique; derive/reconcile `TimesUsed` trong transaction khi tạo/hủy đơn.
- Sửa `DemoDataSeeder`: bỏ hardcode `Used`; sau khi tạo orders, tính lại `TimesUsed` từ orders demo.
- Thêm script/command reconcile một lần cho DB hiện có; hiển thị cảnh báo nếu lệch.

## Verification steps
1. Query đối soát: `SELECT c.Code, c.TimesUsed, (SELECT COUNT(*) FROM Orders o WHERE o.CouponCode=c.Code AND o.Status<>'Cancelled') FROM Coupons c` → khớp sau reconcile.
2. Test checkout+hủy liên tiếp 5 lần → TimesUsed trở về 0/giá trị ban đầu.
3. Test 2 checkout đồng thời ở lượt cuối `MaxUsage` → chỉ 1 thành công, TimesUsed không vượt.

## Links
- Source rule: [[BR-DB-07_denormalized-counters-consistency]]
- Liên quan: [[BR-DB-08_demo-seed-coherence]], [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]]
