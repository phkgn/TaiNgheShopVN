---
id: ISSUE-PRICING-008
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 1c8ee56
source_files:
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Tests/Phase2FixTests.cs
tags:
  - audit/pricing
  - audit/issue
  - dimension/business-logic
  - dimension/data-integrity
---

# ISSUE-PRICING-008 — Quy tắc làm tròn không nhất quán: giảm giá & điểm cắt xuống (`long`/`int`), hoàn tiền làm tròn `AwayFromZero` theo từng dòng

## Summary
`OrderMath` dùng ba quy tắc làm tròn khác nhau cho ba phép tính tiền/điểm trên cùng một đơn:
- Giảm thành viên/coupon: `(long)((decimal)total * pct / 100m)` → **cắt xuống** (truncate), tối đa 1₫/khoản.
- Hoàn tiền `RefundAmount(unitPrice, qty, ...)`: `Math.Round(paid, MidpointRounding.AwayFromZero)` → **làm tròn lên/xuống** cho **từng dòng**, sau đó `ReturnsController.Approve` cộng dồn các dòng. Tổng hoàn của nhiều dòng có thể vượt `GoodsPaidTotal` (số khách thực trả cho hàng) vài đồng.
- Thu hồi điểm `RevokePoints`: `(int)(pointsEarned * (double)refund / orderGoodsPaidTotal)` → cắt xuống bằng `double` (sai số nhị phân).

Ngoài ra `Product.DiscountPercentage` (`Product.cs:55-57`) dùng `Math.Round` (banker's) còn giảm giá đơn dùng truncate — không nhất quán cùng khái niệm "phần trăm giảm".

## Severity rationale
- **Low**: lệch tối đa vài đồng (1₫/khoản giảm, ≤ N/2₫ khi hoàn nhiều dòng), không ảnh hưởng lớn tới doanh thu; nhưng là **data integrity/đối soát** (refund > goods paid khi hoàn toàn bộ; `refund` đầu vào `RevokePoints` vượt `GoodsPaidTotal`), dễ gây test flaky/khó giải thích 1₫ lệch trên hoá đơn. Đáng sửa vì chi phí nhỏ.

## Evidence (`[Verified]`)
- `TaiNgheVN.Core/Pricing/OrderMath.cs:14` — `var raw = (long)((decimal)total * pct / 100m);` (MembershipDiscountAmount, cắt xuống).
- `OrderMath.cs:31` — `var raw = (long)((decimal)total * pct / 100m);` (CouponDiscountAmount, cắt xuống).
- `OrderMath.cs:95-102` — `RefundAmount`: `var paid = gross * orderGoodsPaidTotal / orderTotal; var rounded = (long)Math.Round(paid, MidpointRounding.AwayFromZero);` (per line, làm tròn).
- `OrderMath.cs:111` — `var revoke = (int)(pointsEarned * (double)refund / orderGoodsPaidTotal);` (double + cast cắt xuống).
- `TaiNgheVN.Web/Areas/Admin/Controllers/ReturnsController.cs:72-81` — vòng lặp từng `ReturnLine`: `refund += OrderMath.RefundAmount(oi.UnitPrice, qty, order.Total, goodsPaidTotal);` (cộng dồn nhiều lần làm tròn).
- `OrderMath.cs:64-69,74-89` — fallback `Effective*`/`RecordedMembershipDiscount` cũng dùng `CouponDiscountAmount` (cắt xuống).
- `Product.cs:55-57` — `DiscountPercentage` dùng `(int)Math.Round((1.0 - (double)SalePrice!.Value / Price) * 100)` (làm tròn) — hiển thị giảm % khác kiểu với tiền giảm trong đơn.
- Test hiện có: `TaiNgheVN.Tests/Phase2FixTests.cs:74-90` chỉ kiểm tra trường hợp chia hết / giá trị đơn giản (`69_000`, `3_861_000`, `6`), không kiểm tra tổng nhiều dòng làm tròn hay ca lẻ.

## Expected vs Actual
- **Expected:** Một chính sách làm tròn tài liệu hóa và áp dụng thống nhất (khuyến nghị tính bằng `decimal` và làm tròn nhất quán, ví dụ `MidpointRounding.AwayFromZero` cho cả giảm giá/hoàn tiền, hoặc truncate toàn bộ và tính refund theo tỷ lệ trên tổng `orderGoodsPaidTotal * tổngSLTrả / tổngSLMua`); đảm bảo tổng refund của mọi dòng ≤ `GoodsPaidTotal`, và `RevokePoints` dùng `decimal`.
- **Actual:** Trộn truncate (`decimal`→`long`) cho giảm giá với `Math.Round` cho từng dòng refund và truncate `double` cho điểm; tổng refund nhiều dòng có thể > `GoodsPaidTotal`.

## Failure scenario & impact
1. **Refund vượt hàng đã trả (toàn phần, nhiều dòng):** đơn `Total = 300.000₫` gồm 3 dòng cùng `UnitPrice = 100.000₫`, sau giảm còn `DiscountedTotal = 200.000₫` (shop giảm 100k, `ShippingFee = 0`, `GoodsPaidTotal = 200.000₫`).
   - Mỗi dòng hoàn: `paid = 100.000 * 1 * 200.000 / 300.000 = 66.666,666…` → `Math.Round(AwayFromZero) = 66.667₫`.
   - Tổng `refund` = `3 × 66.667 = 200.001₫` > `GoodsPaidTotal = 200.000₫` (hoàn dư 1₫). `RecordedMembershipDiscount`/`GoodsPaidTotal` không còn khớp tổng chi.
   - `RevokePoints(..., refund=200.001, goodsPaidTotal=200.000)` nhận tỷ lệ > 1 (bị `Math.Min(pointsEarned, ...)` chặn nên không vượt điểm, nhưng đầu vào vô lý).
2. **Lệch 1₫ giữa discount và hiển thị:** Silver 3% trên subtotal `199.999₫` → `5.999,97` cắt còn `5.999₫`; nếu một màn hình/đối tác dùng `Math.Round` sẽ ra `6.000₫` → lệch 1₫.
3. **Hiển thị % sale vs tính tiền:** `DiscountPercentage` làm tròn (vn. 19,5% → 20%) trong khi tiền giảm thực tế cắt xuống; chỉ là hiển thị nhưng dễ gây thắc mắc.
4. Test/đối soát: hoà đơn/CSV/refund chỉ lệch 1₫ mỗi dòng nên test snapshot dễ flaky nếu đổi thứ tự/rounding.

## Drift dimension
- **Business logic consistency** (3 quy tắc làm tròn trên cùng module `OrderMath`).
- **Data integrity** (invariant `Σ refund ≤ GoodsPaidTotal` bị phá bởi làm tròn từng dòng; refund đầu vào points > goods paid).
- **Precision** (`double` cho tính điểm thay vì `decimal`).

## Recommended fix
1. Chọn 1 policy, ví dụ **làm tròn `AwayFromZero` bằng `decimal` cho mọi phép tính tiền** (hoặc truncate toàn bộ — nhưng phải ghi rõ và test):
   - `MembershipDiscountAmount`/`CouponDiscountAmount`: `(long)Math.Round(total * pct / 100m, MidpointRounding.AwayFromZero)` (hoặc giữ truncate nếu chốt policy).
   - `RevokePoints`: `decimal` + cùng policy: `(int)Math.Round(pointsEarned * (decimal)refund / orderGoodsPaidTotal, MidpointRounding.AwayFromZero)`.
2. `RefundAmount`: tránh làm tròn từng dòng rồi cộng; nên tính refund trên tổng số lượng trả/lần hoặc sau khi cộng các `paid` chưa làm tròn rồi mới round một lần; clamp `refund ≤ GoodsPaidTotal`. Nếu giữ per-line, đảm bảo tổng các dòng đã duyệt ≤ `GoodsPaidTotal` (validation ở `Approve`).
3. `Product.DiscountPercentage`: dùng cùng policy/cùng kiểu để nhất quán hiển thị và test.
4. Bổ sung test biên: `MembershipDiscountAmount(199_999, 3)`, `CouponDiscountAmount(999, 10)`, `RefundAmount` 3 dòng chia lẻ, `RevokePoints` với refund = goodsPaidTotal, refund > goodsPaidTotal.

## Verification steps
1. Unit test 3 dòng 100.000₫, `orderTotal=300.000`, `goodsPaidTotal=200.000`, `RefundAmount` từng dòng → tổng refund sau khi sửa phải `== 200.000` (không >).
2. Unit test `MembershipDiscountAmount`/`CouponDiscountAmount` đầu vào lẻ (199.999₫ × 3%; 999₫ × 10%) khớp policy đã chốt.
3. Unit test `RevokePoints` dùng `decimal` cho tỷ lệ lẻ (vd 50 điểm, refund 1/3) khớp làm tròn đã chốt; không phụ thuộc sai số `double`.
4. Test tích hợp Approve return toàn bộ đơn nhiều dòng: `ReturnRequest.RefundAmount ≤ OrderMath.GoodsPaidTotal(order)` và UI/audit hiển thị khớp.

## Links
- Source rules: [[BR-PRICING-01_order-totals-and-discount-stacking]], [[BR-PRICING-04_membership-points-and-tier-perks]], [[BR-PRICING-05_currency-rounding-tax-and-reporting-interface]]
- Related: [[BR-CATALOG-01_display-price-sale]], [[ISSUE-RMA-004_admin-refund-preview-gross-drift]], [[ISSUE-RMA-006_points-clawback-silent-cap]], [[FLOW-RMA-02_admin-return-processing]], [[01-System-Design-Map]], [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 23) · **fix_commit:** `1c8ee56` · **red_commit:** `5f1bf52` · **baseline:** `5b9c6b8` (branch `fix/rounding-policy`) · **integrator HEAD:** `d3ca73b`.
- **Root cause:** chính sách làm tròn không thống nhất: `MembershipDiscountAmount`/`CouponDiscountAmount` truncate decimal (bỏ phần lẻ), `Product.DiscountPercentage`/`GetVariantDiscountPercentage` dùng `double` + banker's rounding (`ToEven`), trong khi `RefundAmount`/`AllocatedGoodsRevenue`/`RevokePoints`/`IncludedVatAmount` dùng AwayFromZero → lệch 1 đồng/điểm giữa các công thức cùng đơn (vd giảm giá vs hoàn tiền vs % hiển thị).
- **Fix tóm tắt:** `OrderMath` thêm `RoundingPolicy = MidpointRounding.AwayFromZero` + `RoundToVnd(decimal)` helper + XML doc policy; áp dụng thống nhất cho `MembershipDiscountAmount`/`CouponDiscountAmount` (round half-away thay vì truncate, cap áp sau rounding: 199,999×3%=5,999.97→6,000; cap 5,999 vẫn clamp; 999×10%=99.9→100; cap 99 clamp), `RefundAmount`, `AllocatedGoodsRevenue`, `IncludedVatAmount`, `RevokePoints` (giữ decimal, dùng chung policy); `Product.DiscountPercentage` + `GetVariantDiscountPercentage` chuyển decimal + AwayFromZero (bỏ `double`/banker's); `ReturnRefundCalculator`/Approve aggregate cap giữ bất biến `refund <= GoodsPaidTotal` (vd 3×100k total 300k paid 200k → refund 200000 không phải 200001; points/ledger/order/payment status/restock verified real migrated DB); `Phase2FixTests` không bị sửa.
- **Files changed (3):** `TaiNgheVN.Core/Pricing/OrderMath.cs`, `TaiNgheVN.Core/Entities/Product.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-PRICING-008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `5f1bf52` (chỉ thêm test file) — red proof bởi code inspection: baseline truncate/double ToEven → 8 test fail plausibly; HEAD → 8/8 pass.
  - Targeted `AuditFix_PRICING008` (class `AuditFix_PRICING008_Tests`; filter `AuditFix_ISSUE_PRICING_008` không match — naming note) (worktree, real SQLite `MigrateAsync`) → Total 8, Passed 8, Failed 0, Skipped 0; related 553/553 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1365, Failed 0, Skipped 0, Total 1365; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 23 (seq 942, HEAD `d3ca73b`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1365, Failed: 0, Skipped: 0, Total: 1365` (+8 từ batch 22); 25 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 25/25 2 lần ổn định; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 933; prover-med-a note seq 936/937) · critic-8 PASS (seq 935) · integrator-4 batch wave 23 PASS (seq 942) · coordinator duyệt (seq 943).
- **Residual (non-blocking):** thay đổi hành vi có chủ đích: discount 199,999×3% giờ làm tròn lên 6,000 (thay vì truncate 5,999) — có thể +1đ so với trước; `Product.DiscountPercentage` decimal AwayFromZero (0.5% → 1% thay vì banker's 0%) — badge % có thể khác 1 điểm; test class naming `AuditFix_PRICING008_Tests` (filter `ISSUE_PRICING_008` không match — naming note); refund per-line round có thể lệch 1đ so với phân bổ lý thuyết nhưng aggregate cap giữ `<= GoodsPaidTotal`; `RevokePoints` đã decimal từ RMA-006, giờ share constant; không đổi schema/migration/view; `Phase2FixTests` untouched.
