---
id: ISSUE-PAYMENT-014
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: feab1e7
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Views/Checkout/Success.cshtml
tags:
  - audit/payment
  - drift/cross-layer
  - drift/error-handling
---

# ISSUE-PAYMENT-014 — `MoMoReturn` báo "thanh toán thành công" bất kể kết quả confirm; callback thất bại không được lưu nhận/không dọn session

## Summary
[Verified] Trong `MoMoReturn`, khi `payload.ResultCode == 0` và chữ ký/amount/ownership hợp lệ, code gọi `ConfirmMoMoOrderIfPendingAsync(...)` nhưng **bỏ qua giá trị trả về** rồi luôn set `TempData["Success"] = "Thanh toán MoMo thành công!..."` và redirect Success. Nếu đơn không còn `Pending` (đã bị hủy, hoặc trạng thái khác), confirm trả `false` nhưng khách vẫn được báo thanh toán thành công. Ngoài ra nhánh `ResultCode != 0` chỉ set `TempData["Error"]` và redirect, không ghi `OrderLog`/payment failure, không xóa `MoMoPay_{id}` session (QR cũ vẫn hiển thị trên Success nếu còn), và `MoMoIpn` nhánh non-zero chỉ `LogInformation` — không có dấu vết DB về lần thanh toán thất bại.

## Severity rationale
Low: chủ yếu sai thông báo/audit, không tạo ghi nhận tiền sai (state guard `Status==Pending` vẫn bảo vệ); nhưng gây khách hiểu nhầm đã trả tiền khi đơn đã hủy/không đổi trạng thái, và mất dấu vết các lần thanh toán thất bại cho đối soát/hỗ trợ.

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:754-760` (`MoMoReturn`):
  ```
  if (payload.ResultCode == 0)
  {
      await ConfirmMoMoOrderIfPendingAsync(order, payload.TransId, "MoMo Return", HttpContext.RequestAborted);
      HttpContext.Session.Remove($"MoMoPay_{orderId}");
      TempData["Success"] = $"Thanh toán MoMo thành công! Mã giao dịch: {payload.TransId}";
      return RedirectToAction(nameof(Success), new { orderId });
  }
  ```
  — không kiểm tra bool trả về.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:668-671`: `ConfirmMoMoOrderIfPendingAsync` trả `false` nếu `PaymentMethod != MoMo || Status != Pending`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:762-764`: nhánh `ResultCode != 0` chỉ set `TempData["Error"]` + redirect `Success`; không `_db.OrderLogs.Add`, không remove `MoMoPay_{orderId}`, không lưu failed transaction.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:800-804` (`MoMoIpn`): `ResultCode != 0` chỉ `_logger.LogInformation(...)`; trả `204`; không lưu DB.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:1208-1218` (`Success`): nếu MoMo + Pending + `ReadMoMoSession` != null sẽ hiển thị lại QR/PayUrl cũ; nhánh Return failure không remove session → QR cũ (có thể đã dùng/hết hạn) vẫn hiện kèm nút "Tạo lại mã MoMo" (`Success.cshtml:120-162`).
- `TaiNgheVN.Web/Views/Checkout/Success.cshtml:29-36`: heading/subtitle dựa `isPendingMoMo` (Status==Pending); nếu order Cancelled thì hiển thị heading "Đặt hàng thành công" mặc định + `TempData` không được render ở view này (Success.cshtml không đọc TempData) → thông báo thành công/lỗi thực tế bị mất hoàn toàn; người dùng chỉ thấy trạng thái "Đã huỷ" trên bảng.

## Expected vs Actual
- Expected: `MoMoReturn` chỉ báo thành công khi `ConfirmMoMoOrderIfPendingAsync` trả true (hoặc payment đã được confirm trước đó với cùng transId — idempotent success); nếu order đã Cancelled thì báo đơn đã hủy/không thể xác nhận thanh toán, ghi log cảnh báo để đối soát/hoàn tiền. Các lần thanh toán thất bại (Return/IPN resultCode≠0) nên được ghi nhận (payment transaction/log) và UI hiển thị trạng thái thất bại có thể thử lại; session QR cũ được dọn/đánh dấu hết hạn.
- Actual: luôn báo thành công khi resultCode=0; failure không lưu vết DB; session QR cũ còn; thông báo TempData không được Success view render.

## Failure scenario & impact
[Verified theo code; kịch bản]:
- Khách tạo đơn MoMo, đơn bị hủy (tab khác/admin) trong lúc khách vẫn hoàn tất trên MoMo → `MoMoReturn` resultCode 0: `Confirm...` trả false (order Cancelled) → code vẫn set `TempData["Success"]="Thanh toán MoMo thành công"` → redirect Success (order Cancelled) → view hiển thị heading "Đặt hàng thành công" + trạng thái "Đã huỷ"; khách không được cảnh báo tiền đã bị trừ vào đơn đã hủy, shop không có log cảnh báo (ngoài việc IPN có thể chỉ log/204), khó hoàn tiền.
- Khách bấm hủy thanh toán trên MoMo (resultCode≠0) → Return set Error trong TempData nhưng Success view không render TempData → khách không thấy lý do; Session vẫn giữ QR/PayUrl cũ nên Success hiển thị lại QR cũ + nút "Tạo lại mã MoMo", dễ hiểu nhầm QR còn hiệu lực.
- IPN thất bại (resultCode≠0) → chỉ log info server; không có payment attempt nào lưu để đối soát khi khách khiếu nại.

## Drift dimension
Cross-layer contract/feedback (TempData không được render ở view; message success không khớp state) + error handling/audit (failure không persist) + state sync (session QR cũ).

## Recommended fix
1. `MoMoReturn`: bắt `var confirmed = await Confirm...`; nếu `ResultCode == 0`:
   - Nếu `confirmed == true` hoặc order đã `Confirmed` với giao dịch/transId trùng (idempotent) → báo thành công.
   - Nếu order `Cancelled`/khác → ghi `OrderLog`/payment record cảnh báo "MoMo thu tiền cho đơn không còn Pending", báo khách liên hệ hỗ trợ/hoàn tiền; không báo thành công.
2. Lưu payment attempt (`PaymentTransaction` status Failed/Cancelled với `resultCode`, `message`, `transId`, `source=Return|IPN`) cho cả non-zero; xóa/đánh dấu session QR cũ khi failure/confirm.
3. Success view hiển thị `TempData["Success"]`/`TempData["Error"]` (hoặc dùng ViewBag/alert partial) để thông báo không bị mất.
4. Với Success page: khi `TempData["Error"]` từ Return, vẫn hiển thị nút "Tạo lại mã MoMo" hợp lý nhưng nêu rõ mã cũ đã thất bại/hết hạn.

## Verification steps
- Giả lập MoMo Return `resultCode=0` cho order đã `Cancelled` → không hiển thị "Thanh toán MoMo thành công"; có log/DB cảnh báo; UI nói đơn đã hủy/liên hệ.
- Return `resultCode=1006` (khách hủy) → Success view hiển thị thông báo lỗi đã set; session `MoMoPay_{id}` được dọn hoặc đánh dấu; DB có payment attempt Failed.
- IPN non-zero → có bản ghi payment attempt/OrderLog (không chỉ ILogger).
- Return `resultCode=0` cho order Pending bình thường → confirm true, thông báo thành công như cũ.
- Kiểm tra TempData success/error hiển thị sau redirect Success.

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]]
- Liên quan: [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]], [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 24) · **fix_commit:** `feab1e7` · **red_commit:** `8cff087` · **baseline:** `d3ca73b` (branch `fix/momo-return`) · **integrator HEAD:** `f354e86`.
- **Root cause:** `MoMoReturn` flash Success (`TempData["Success"]`) vô điều kiện khi `resultCode=0` bất kể `ProcessMoMoPaidEventAsync` outcome (Orphan/Duplicate/Refunded/Error) → đơn Cancelled/Refunded/duplicate vẫn báo "thanh toán thành công" gây hiểu nhầm; Return/IPN non-zero không lưu `PaymentTransaction` Failed/resultCode/message; Return không clear session; view Success không hiển thị lỗi/chi tiết thất bại/retry.
- **Fix tóm tắt:** `MoMoReturn` branch theo outcome `ProcessMoMoPaidEventAsync`: chỉ `Confirmed`/`Replay` → Success TempData; `Orphan` (Cancelled+unpaid/legacy Cancelled+Paid) → Error kèm giải thích hủy/hoàn + orphan Paid tx/OrderLog; `Duplicate` → Error + duplicate tx/log; `Refunded` → Error + Duplicate tx/log không resurrect `Refunded→Paid`; `Error`/default → generic error; xóa session `MoMoPay_{id}` mọi path `resultCode=0`; thêm `RecordMoMoFailureAsync` (tx-null/existing) tạo/cập nhật `PaymentTransaction` Failed với resultCode/message/transId/source idempotent cho Return/IPN non-zero, IPN vẫn 204; OrderLog warning terminal-idempotent; `Success.cshtml` render TempData alert encoded + chi tiết failed gần nhất + retry; sửa fixture 2 dòng `SeedMoMoOrderAsync` (Refunded set `PaidAmount/PaidAtUtc`) — justified, không weaken assertion; giữ PAYMENT-013 `RequestAborted`/status code.
- **Files changed (3):** `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Views/Checkout/Success.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-014_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `8cff087` (chỉ thêm test file) — red rerun độc lập seq 960 → **7 failed / 2 passed** trên baseline (tx-null Return/IPN không có Failed row; existing-Pending tx thiếu TransId/source; IPN legacy session key còn; Refunded Return flash success; Cancelled+Paid legacy...); HEAD → 9/9 pass.
  - Targeted `AuditFix_ISSUE_PAYMENT_014` (worktree, real in-memory SQLite `MigrateAsync`) → Total 9, Passed 9, Failed 0, Skipped 0; related 173/173 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1374, Failed 0, Skipped 0, Total 1374; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 24 (seq 963, HEAD `f354e86`): build 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`), `Passed: 1387, Failed: 0, Skipped: 0, Total: 1387` (+22); 25 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 14 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 957) · critic-8 PASS (seq 960) · integrator-4 batch wave 24 PASS (seq 963) · coordinator duyệt (seq 965).
- **Residual (non-blocking):** terminal hardening (Refunded/Cancelled+Paid replay) không có dedicated red test riêng (verified code/prover); `RecordMoMoFailureAsync` ghi Failed tx cho non-zero Return/IPN idempotent nhưng nhiều callback fail cùng transId cập nhật lại resultCode/message (tx row giữ 1); IPN non-zero vẫn trả 204 (MoMo không retry — đúng spec); session legacy chỉ clear path `resultCode=0`/failure; view Success hiển thị `TempData["Error"]`/failed details (Razor encode); fixture Refunded `PaidAmount/PaidAtUtc` sửa 2 dòng justified; không migration/model change; test 9 fact real SQLite.
