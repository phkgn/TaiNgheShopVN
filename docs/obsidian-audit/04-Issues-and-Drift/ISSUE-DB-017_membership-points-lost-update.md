---
id: ISSUE-DB-017
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
tags:
  - audit/db
  - db/concurrency
  - db/counter
  - db/points
---

# ISSUE-DB-017 — Cộng/trừ `MembershipPoints` bằng read-modify-write, mất cập nhật khi đồng thời

## Summary
Điểm thành viên được cộng khi đơn chuyển `Delivered` (`Admin/OrdersController.UpdateStatus`) và trừ khi duyệt RMA (`Admin/ReturnsController.Approve`) bằng cách đọc `AppUser` tracked, tính `+=`/`Math.Max(0, ...)` rồi `SaveChanges`. Không có conditional `ExecuteUpdate`, không bump `ConcurrencyStamp` của IdentityUser → hai giao dịch đồng thời trên cùng buyer ghi đè nhau (lost update).

## Severity rationale
Medium: điểm quyết định hạng thành viên/chiết khấu/freeship; mất điểm hoặc trừ sai ảnh hưởng quyền lợi khách và giá trị đơn sau; cần 2 sự kiện đồng thời trên cùng user nên tần suất thấp nhưng hậu quả tài chính.

## Evidence
- `Areas/Admin/Controllers/OrdersController.cs:158-164`: `var buyer = await _db.Users.FindAsync(order.UserId); if (buyer is not null) buyer.MembershipPoints += order.PointsEarned;` trong transaction nhưng chỉ tracked update — [Verified].
- `Areas/Admin/Controllers/ReturnsController.cs:89-96`: `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke);` — [Verified].
- `AppDbContext.cs` cấu hình `AppUser` `:38-45` không có concurrency token riêng; `IdentityUser.ConcurrencyStamp` mặc định của Identity nhưng code không đổi stamp khi sửa điểm → UPDATE `WHERE Id`/stamp cũ vẫn khớp — [Verified theo cơ chế EF/Identity].
- Không có `ExecuteUpdateAsync` cho `MembershipPoints` ở hai controller trên; so sánh `CheckoutController.cs:296-301` conditional update cho coupon — [Verified].
- Test hiện tại chỉ gọi tuần tự (`ProductionHardeningTests.cs:155`, 2 lần `UpdateStatus` trên 2 đơn khác trạng thái) → không phát hiện race — [Verified].
- Live DB: số user demo có nhiều mức điểm; không có log audit điểm để đối soát — [Verified].

## Expected vs Actual
- Expected: mỗi sự kiện Delivered/Return cập nhật điểm atomic (ví dụ `UPDATE AspNetUsers SET MembershipPoints = MembershipPoints + @delta WHERE Id=@uid`, clamp 0 bằng CASE khi trừ) trong cùng transaction; kết quả cộng dồn đủ.
- Actual: đọc giá trị cũ và ghi đè; hai request đồng thời cùng đọc `1000`, lần lượt ghi `1000+X` rồi `1000+Y` (nếu Y từ cùng base) → mất `X` hoặc `Y`.

## Failure scenario & impact
Admin A và Admin B lần lượt bấm Delivered cho 2 đơn khác nhau (200 và 300 điểm) của cùng khách có 1000 điểm, gần như đồng thời. Cả hai context đọc buyer.MembershipPoints=1000; A lưu 1200; B lưu 1300 (đè 1200) → khách mất 200 điểm, có thể tụt hạng Bạc/Vàng và mất chiết khấu/freeship. Tương tự đồng thời Delivered (+X) và Approve RMA (−Y): kết quả chỉ có một thay đổi. Test tuần tự vẫn pass.

## Drift dimension
Edge cases/data integrity (race, lost update) + Architecture/SSOT (điểm dẫn xuất từ Orders không reconcile).

## Recommended fix
- Dùng atomic UPDATE trong transaction:
  - Cộng: `_db.Users.Where(u => u.Id == uid).ExecuteUpdateAsync(s => s.SetProperty(u => u.MembershipPoints, u => u.MembershipPoints + order.PointsEarned))`.
  - Trừ: tương tự với `Math.Max(0, u.MembershipPoints - revoke)` (EF dịch `Math.Max`/CASE) hoặc đọc lại có lock.
- Nếu giữ tracked, phải bump `buyer.ConcurrencyStamp = Guid.NewGuid().ToString()` và bắt `DbUpdateConcurrencyException` retry.
- Cân nhắc bảng ledger điểm (`MembershipPointLog`) để đối soát/khôi phục; thêm test concurrent 2 order cùng buyer.

## Verification steps
1. Test 2 `UpdateStatus(Delivered)` đồng thời (2 DbContext, SQLite file) cho 2 đơn cùng buyer → điểm cuối = điểm đầu + tổng PointsEarned.
2. Test đồng thời Delivered và Approve RMA → điểm cuối đúng hiệu số.
3. Kiểm tra không âm điểm khi trừ vượt.

## Links
- Source rule: [[BR-DB-07_denormalized-counters-consistency]]
- Liên quan: [[ISSUE-DB-004_return-approve-not-idempotent]], [[ISSUE-DB-011_tests-ensurecreated-mask-drift]]
