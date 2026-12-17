---
id: ISSUE-RMA-006
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Entities/ReturnRequest.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/rma
  - issue
  - data-integrity
  - points
---

# ISSUE-RMA-006 — Thu hồi điểm bị "xóa nợ" im lặng khi khách đã tiêu điểm, không có ledger

## Summary
Khi Approve, điểm hoàn trả bị trừ bằng `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke)`. Nếu khách đã tiêu điểm (số dư < `revoke`), phần thiếu bị bỏ qua vĩnh viễn; hệ thống không lưu/căn cứ nào cho thấy đã thu hồi bao nhiêu điểm, không audit points, và `revoke` làm tròn xuống (`(int)` cast), base luôn là `order.PointsEarned` đầy đủ. `MembershipLevel` là computed từ `MembershipPoints` nên không có drift level lưu cứng. [Verified]

## Severity rationale
- **Medium**: sai lệch điểm tích lũy/membership (giảm nhẹ thất thoát ưu đãi tương lai), không có dấu vết để đối soát; nhưng không phải lỗ hổng bypass trực tiếp. Nếu kết hợp [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] thì revoke bị tính lặp trên cùng `order.PointsEarned`.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:89-97` — điều kiện revoke và `buyer.MembershipPoints = Math.Max(0, buyer.MembershipPoints - revoke);`.
- `TaiNgheVN.Core/Pricing/OrderMath.cs:108-114` — `var revoke = (int)(pointsEarned * (double)refund / orderGoodsPaidTotal);` (cắt phần thập phân, dùng `double` thay vì `decimal`), `Math.Min(pointsEarned, revoke)`.
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:101-102` — audit log chỉ ghi `{ Status, Refund }`, không ghi số điểm đã thu hồi; `ReturnRequest` entity không có field `PointsRevoked` (`ReturnRequest.cs:12-37`).
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:157-164` — điểm chỉ cộng khi Delivered (`buyer.MembershipPoints += order.PointsEarned`), không có ledger giao dịch điểm.
- `TaiNgheVN.Core/Entities/AppUser.cs:19-22` — `MembershipLevel`/`DiscountPercent` computed từ `MembershipPoints` (không có field level riêng → không drift lưu trữ) [Verified — đạt].

## Expected vs Actual
- **Expected**: số điểm thu hồi phản ánh đúng tỷ lệ hoàn (làm tròn nhất quán bằng `decimal`), tổng thu hồi trên một đơn ≤ `PointsEarned`; nếu khách không đủ điểm thì ghi nhận công nợ/âm hoặc chặn/ghi log rõ ràng; lưu ledger + audit.
- **Actual**: `Math.Max(0, ...)` cắt im lặng phần không thu được; không lưu số đã thu hồi; revoke tính lại từ `order.PointsEarned` cho mỗi request; không có audit chi tiết điểm.

## Failure scenario & impact
- Đơn Delivered cộng 50 điểm; khách dùng/tiêu hết 45 điểm, còn 5 điểm.
- Return được duyệt hoàn 100% hàng → `revoke = 50`; code set `MembershipPoints = Max(0, 5 - 50) = 0` → 45 điểm bị xóa nợ.
- Trường hợp khác: 2 request Approved cho cùng đơn (do ISSUE-RMA-001) → revoke tính 50 + 50 dù `PointsEarned = 50` (nếu điểm hiện tại đủ).
- **Impact**: thất thoát giá trị membership; không thể audit/giải trình khi khách hỏi "tại sao mất điểm"; báo cáo điểm không đối soát được.

## Drift dimension
- Edge cases/data integrity (clawback biên, rounding); business logic consistency; architecture/SSOT (không có ledger điểm).

## Recommended fix
1. Lưu ledger biến động điểm (bảng `PointTransactions` hoặc tối thiểu `PointsRevoked` trên `ReturnRequest` + audit field) và trừ theo nguyên tắc không vượt `PointsEarned − đã revoke`.
2. Xử lý thiếu điểm: hoặc cho phép âm có kiểm soát, hoặc ghi công nợ/flag để admin xử lý; không âm thầm `Max(0, ...)`.
3. Tính `revoke` bằng `decimal` với `MidpointRounding` nhất quán; đưa vào unit test cho các tỷ lệ lẻ.
4. Ghi số điểm thu hồi vào AuditLog (`Approve` newValues).

## Verification steps
- Unit test `OrderMath.RevokePoints` cho các tỷ lệ lẻ (ví dụ 50 điểm, refund/paid = 1/3) → assert làm tròn theo quy tắc đã chọn.
- Test Approve với user có `MembershipPoints = 5`, đơn `PointsEarned = 50`, return full → assert có bản ghi/audit phản ánh 45 điểm không thu hồi được (hoặc trạng thái nợ theo thiết kế).
- Test 2 request Approved cùng đơn → tổng điểm trừ ≤ `PointsEarned`.

## Links
- Source flow: [[FLOW-RMA-02_admin-return-processing]]
- Related: [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-RMA-007_return-not-synced-order-reports]]
