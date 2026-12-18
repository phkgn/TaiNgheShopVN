---
id: ISSUE-STOCK-010
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: ca063d3
source_files:
  - TaiNgheVN.Web/Views/Products/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml
  - TaiNgheVN.Core/Entities/Review.cs
  - TaiNgheVN.Core/Utils/DateTimeExtensions.cs
tags:
  - audit/stock
  - issue
  - timezone
  - drift
---

# ISSUE-STOCK-010 — Ngày đánh giá lệch timezone: storefront in `CreatedDate` UTC thô, admin dùng `ToLocalFromUtc()`

## Summary
`Review.CreatedDate` lưu UTC (`DateTime.UtcNow`). Trang admin moderation hiển thị đúng giờ địa phương qua `ToLocalFromUtc()`, nhưng trang chi tiết sản phẩm in trực tiếp `review.CreatedDate.ToString("dd/MM/yyyy")` → lệch ngày so với admin cho các review tạo trong khoảng 00:00–07:00 giờ Việt Nam (UTC+7). [Verified]

## Severity rationale
Low: chỉ sai ngày hiển thị (không ảnh hưởng lưu trữ/luật nghiệp vụ), nhưng gây mâu thuẫn hiển thị giữa 2 màn hình cùng dùng chung entity và dễ nhân rộng nếu copy pattern. [Verified]

## Evidence
- `TaiNgheVN.Core/Entities/Review.cs:21`: `public DateTime CreatedDate { get; set; } = DateTime.UtcNow;`
- `TaiNgheVN.Web/Views/Products/Details.cshtml:490`: `<span class="review-item__date">@review.CreatedDate.ToString("dd/MM/yyyy")</span>` — không convert local.
- `TaiNgheVN.Web/Areas/Admin/Views/Reviews/Index.cshtml:78`: `@r.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy HH:mm")` — convert local đúng convention.
- Convention toàn repo: `DateTimeExtensions.ToLocalFromUtc()` (`TaiNgheVN.Core/Utils/DateTimeExtensions.cs`), được dùng ở Inventory/Orders/Dashboard (`Views/Inventory/Index.cshtml:191`, `Views/Dashboard/Index.cshtml:277`, ...). [Verified]
- `ProductsController.AddReview` không set `CreatedDate` → dùng default `DateTime.UtcNow` (`ProductsController.cs:155-163`). [Verified]

## Expected vs Actual
- **Expected**: Ngày hiển thị trên storefront và admin cùng convert từ UTC sang giờ địa phương (hoặc cùng format theo một helper).
- **Actual**: Review tạo lúc 00:30 ngày 17/12 giờ VN (17:30 UTC ngày 16/12) → storefront hiển thị "16/12/2026", admin hiển thị "17/12/2026 00:30".

## Failure scenario & impact
- Khách/CSKH đối chiếu ngày đánh giá giữa storefront và admin thấy lệch 1 ngày; báo cáo/ticket khiếu nại về thời điểm review khó xác minh.
- Nếu dữ liệu review demo seed bằng `OrderDate` UTC cũng gặp hiện tượng tương tự.

## Drift dimension
Cross-layer contract drift (UI storefront vs UI admin vs lưu trữ UTC) + timezone edge case.

## Recommended fix
- Đổi `Details.cshtml:490` thành `@review.CreatedDate.ToLocalFromUtc().ToString("dd/MM/yyyy")` (thêm `@using TaiNgheVN.Core`/namespace tương ứng nếu cần, như các view khác đang dùng).
- Rà soát các chỗ hiển thị ngày review/ngày khác chưa qua `ToLocalFromUtc()` (grep `CreatedDate.ToString|OrderDate.ToString` trong Views).

## Verification steps
1. Seed/tạo review có `CreatedDate = new DateTime(2026,12,16,17,30,0, DateTimeKind.Utc)` (tương đương 00:30 17/12 giờ VN, cấu hình TZ Asia/Ho_Chi_Minh).
2. Mở `/Products/Details/{id}` → ngày hiển thị 17/12/2026, khớp `/Admin/Reviews`.

## Links
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[BR-STOCK-07_review-moderation-and-visibility]]

## Fix Verification
- **Status:** fixed (batch wave 19) · **fixed_commit:** `ca063d3` + verification test-only `f0819ca` · **baseline:** `d90aaf5` (branch `fix/review-date-tz`; product fix ca063d3 đã ở base qua DB-012) · **integrator HEAD:** `5cedb7b`.
- **Root cause:** `Views/Products/Details.cshtml` render `review.CreatedDate.ToString("dd/MM/yyyy")` raw UTC → ngày review lệch (đặc biệt 17:00Z–23:59Z thành ngày hôm sau ở VN); đã được DB-012 (`ca063d3`) sửa as domino (đổi sang `ToLocalFromUtc()` + fixed store TZ VN); Admin Reviews/Index đã đúng.
- **Fix tóm tắt:** xác nhận symptom đã fixed bởi DB-012 (`ca063d3`) trong base; worker chỉ thêm test-only verification commit `f0819ca` (không sửa product): test `ToLocalFromUtc` boundary 17:30Z → 17/12 00:30 VN next day, Unspecified DB kind → UTC, midnight 16:59:59Z/17:00Z, Review default `CreatedDate` UtcNow, real SQLite migrated review reload giữ UTC ticks, Details + Admin Reviews dùng `ToLocalFromUtc` boundary; xác nhận UTC storage preserved.
- **Files changed (1, test-only):** `TaiNgheVN.Tests/AuditFix_ISSUE_STOCK_010_Tests.cs` (mới).
- **Commands + raw result:**
  - Verification test-only `f0819ca` (branch `fix/review-date-tz`, baseline `d90aaf5` đã có `ca063d3`) — targeted `AuditFix_ISSUE_STOCK_010` (worktree) → Total 6, Passed 6, Failed 0, Skipped 0; related 302/302 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1147, Failed 0, Skipped 0, Total 1147; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 19 (seq 837, HEAD `5cedb7b`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1223, Failed: 0, Skipped: 0, Total: 1223` (+103); 23 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 818) · critic-7 PASS (seq 821) · integrator-4 batch wave 19 PASS (seq 837) · coordinator duyệt (seq 838).
- **Resolved by:** [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (`ca063d3`).
- **Residual (non-blocking):** không có product change trong branch này (symptom fixed bởi DB-012); test-only verification (6 fact); review date chỉ hiển thị 2 nơi (Details + Admin Reviews/Index), không có Review JSON/API; `ToLocalFromUtc` dùng fixed store TZ VN (ADMIN-007); nếu thêm màn hình review khác phải dùng `ToLocalFromUtc`; test controller/view source + real DB reload.
