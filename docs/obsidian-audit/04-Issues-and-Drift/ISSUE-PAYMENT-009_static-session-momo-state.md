---
id: ISSUE-PAYMENT-009
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: e21f812
source_files:
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Program.cs
tags:
  - audit/payment
  - drift/ssot
  - drift/state-sync
  - drift/operations
---

# ISSUE-PAYMENT-009 — Trạng thái giao dịch MoMo lưu bằng Session in-memory + static `ConcurrentDictionary` toàn process: mất state khi restart, leak entry, không nhất quán đa instance

## Summary
[Verified] `CheckoutController` giữ `MoMoOrderId`/PayUrl trong `HttpContext.Session` (`MoMoPay_{orderId}`) và 2 static `ConcurrentDictionary` (`LatestMoMoOrderIds`, `LastMoMoQueryAt`). Session dùng `AddDistributedMemoryCache()` (in-memory per process). Entry static chỉ bị xóa khi `TrySyncMoMoOrderStatusAsync` tự confirm thành công; confirm qua IPN/Return không xóa `LatestMoMoOrderIds`/`LastMoMoQueryAt`; entry không có TTL/cap → phình bộ nhớ theo số đơn. Restart/multi-instance mất khả năng query MoMo (đơn Pending không có IPN công khai sẽ không bao giờ tự confirm), và state giữa các request phụ thuộc node xử lý.

## Severity rationale
Medium: mất khả năng xác nhận thanh toán khi restart/scale (đơn đã trả nhưng Pending nếu IPN không tới, hoặc IPN tới node không có gì? IPN thực ra stateless parse orderId nên vẫn confirm được — trừ khi IPN không cấu hình được; query sync mới mất state), rò rỉ bộ nhớ dài hạn, vi phạm SSOT (state giao dịch nằm ở RAM controller thay vì DB).

## Evidence
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:567-568`:
  `private static readonly ConcurrentDictionary<int, string> LatestMoMoOrderIds = new();`
  `private static readonly ConcurrentDictionary<int, DateTimeOffset> LastMoMoQueryAt = new();`
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:570-576` (`StoreMoMoSession`): ghi `Session.SetString($"MoMoPay_{orderId}", json)` + `LatestMoMoOrderIds[orderId] = result.MoMoOrderId`.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:578-584` (`ResolveMoMoOrderId`): chỉ đọc Session rồi fallback static dict.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:600-603`: throttle dùng static `LastMoMoQueryAt[order.Id] = now`; `620-627`: chỉ remove `MoMoPay_{id}`, `LatestMoMoOrderIds`, `LastMoMoQueryAt` khi `confirmed == true` trong nhánh query; `MoMoReturn` (`757`) chỉ remove Session, không remove static dicts; `MoMoIpn` (`796-799`) không remove gì.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:631-637` (`ReadMoMoSession`): catch mọi lỗi deserialize → null (im lặng).
- `TaiNgheVN.Web/Program.cs:212-223`: `AddDistributedMemoryCache()` + `AddSession` (session lưu RAM process, không Redis/DB); `Program.cs:196-199` HttpClient/Service scoped.
- `TaiNgheVN.Web/Controllers/CheckoutController.cs:567-568` không có bất kỳ `TryRemove`/TTL ngoài nhánh `621-627`.

## Expected vs Actual
- Expected: `MoMoOrderId`/requestId/amount/status/transId là dữ liệu giao dịch lưu DB (theo order, có unique), query/khôi phục được sau restart, dùng chung giữa các instance; throttle có thể dùng cache phân tán hoặc chấp nhận per-instance nhưng không ảnh hưởng đúng đắn; PayUrl/QR lưu DB hoặc tái tạo từ giao dịch.
- Actual: state nằm RAM (Session + static), mất khi restart, không chia sẻ giữa instance; dict tăng dần không giới hạn cho các đơn không được confirm qua query nhánh đó.

## Failure scenario & impact
[Verified theo code]:
- **Restart giữa thanh toán**: khách mở trang Success → app restart (deploy/hot reload) → Session (in-memory) mất + static dict rỗng → `ResolveMoMoOrderId` null → `TrySyncMoMoOrderStatusAsync` return false → `PaymentStatus` mãi `Pending`. Nếu MoMo không gọi được IPN (localhost, thiếu `IpnBaseUrl`, firewall) khách đã trả tiền nhưng đơn treo Pending; QR cũng biến mất khỏi Success (`ReadMoMoSession` null) → nút "Tạo mã thanh toán MoMo" tạo giao dịch mới ([[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]]).
- **Multi-instance / load balancer**: request Success rơi node B không có Session/static của node A → không query/không hiển thị QR; IPN về node C vẫn confirm được nếu có public URL, còn nếu không thì treo.
- **Memory leak**: mỗi đơn MoMo tạo/PayWithMoMo ghi 1 entry `LatestMoMoOrderIds`; đơn hủy/bỏ dở không bao giờ bị remove → tăng dần theo số đơn trong vòng đời process; `LastMoMoQueryAt` cũng giữ entry cho mọi order từng poll.
- **Session timeout 30'** (`Program.cs:216`) → mất QR/PayUrl trên Success cho khách quay lại sau 30 phút; không có nguồn DB để khôi phục.

## Drift dimension
Architecture/SSOT (state giao dịch ở controller RAM) + state sync (Session/static vs DB) + data integrity/khả năng phục hồi sau restart + operations.

## Recommended fix
1. Chuyển `MoMoOrderId`, `RequestId`, `PayUrl`, `QrCodeUrl`, `Amount`, `Status`, `TransId` vào bảng `PaymentTransactions` gắn `OrderId` (xem [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]]); `ResolveMoMoOrderId` truy vấn DB theo order (giao dịch active mới nhất).
2. Bỏ static `LatestMoMoOrderIds`; throttle query dùng `IMemoryCache` có `SlidingExpiration`/`AbsoluteExpiration` hoặc ghi `LastQueriedAt` trên giao dịch; chấp nhận mất throttle khi restart (không ảnh hưởng correctness).
3. Xóa/đánh dấu giao dịch cũ khi confirm IPN/Return/Query (idempotent) và khi hủy đơn.
4. Nếu cần Session cho UI (PayUrl), chỉ xem như cache hiển thị; luôn fallback DB để render QR/trạng thái.

## Verification steps
- Tạo đơn MoMo Pending (có giao dịch), restart app → `Success`/`PaymentStatus` vẫn resolve được `momoOrderId` từ DB, hiển thị QR và query MoMo được.
- Chạy 2 instance sau load balancer (hoặc mô phỏng bằng 2 scope/process) → request Success/PaymentStatus ở node khác vẫn hoạt động.
- Gửi IPN thành công → entry static/cache liên quan được dọn (nếu còn) hoặc giao dịch DB chuyển Paid.
- Tạo N đơn MoMo rồi hủy/không confirm → kiểm tra bộ nhớ/cache không giữ N entry vĩnh viễn (dùng `IMemoryCache` size limit/expiry).

## Links
- Source flows: [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]]
- Liên quan: [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]], [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]], [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]]
- Tổng hợp: [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 19) · **fix_commit:** `e21f812` · **red_commit:** `b1eb805` · **baseline:** `3e1ee84` (branch `fix/momo-state`) · **integrator HEAD:** `5cedb7b`.
- **Root cause:** phần còn lại của state MoMo dùng static/session ngoài DB: throttle query MoMo 2s bằng static `LastMoMoQueryAt`/dictionary, session `MoMoPay_{orderId}` stale không được dọn khi Pending hết hạn, Return failure không clear session/Failed guard, Admin cancel không retire `PaymentTransaction` Pending → restart/cross-node/retry trạng thái lệch dù DB `PaymentTransactions` đã là SSOT từ PAYMENT-003.
- **Fix tóm tắt:** base đã có DB `PaymentTransactions` SSOT (PAYMENT-003, không static `LatestMoMoOrderIds`); fix thay throttle query MoMo bằng `IMemoryCache` per-order (2s, `Size=1`, resolve từ `RequestServices`, không static dictionary), `ExpireStaleMoMoTransactionsAsync` conditional `ExecuteUpdate Pending→Failed` khi `CreatedAt <= now−15m` sau non-paid query + detach + xóa session legacy, `hadExpiredPending` xóa `MoMoPay_{orderId}` session khi Pending hết hạn bị supersede, `MarkMoMoTransactionFailedAsync` no-op cho `Failed` (cùng Paid/Duplicate/Superseded), `MoMoReturn` failure clear legacy session; Admin `OrdersController` cancel mark `PaymentTransaction` Pending → Failed/CompletedAt/Note trong cùng transaction; restart/new DI root/empty Session test render persisted PayUrl/QR/deeplink + PaymentStatus từ DB (DB authoritative).
- **Files changed (3):** `TaiNgheVN.Web/Controllers/CheckoutController.cs`, `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE_PAYMENT-009_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `b1eb805` (chỉ thêm test file) — red proof bởi code inspection: baseline static throttle/session stale/cancel không retire tx; HEAD → 7/7 pass.
  - Targeted `AuditFix_ISSUE_PAYMENT_009` (worktree) → Total 7, Passed 7, Failed 0, Skipped 0; related 294/294 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 1175, Failed 0, Skipped 0, Total 1175; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 19 (seq 837, HEAD `5cedb7b`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1223, Failed: 0, Skipped: 0, Total: 1223` (+103); 23 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 829) · critic-8 PASS (seq 833) · integrator-4 batch wave 19 PASS (seq 837) · coordinator duyệt (seq 838).
- **Residual (non-blocking):** throttle query MoMo 2s bằng `IMemoryCache` per-instance (multi-instance mỗi node throttle riêng — DB vẫn authoritative, chỉ giảm tải gateway); session `MoMoPay_{orderId}` legacy vẫn đọc như fallback khi 0 `PaymentTransaction` cùng ProviderOrderId parse được (giữ đơn cũ trước migration); `ExpireStaleMoMoTransactionsAsync` chạy trên query non-paid (nếu không poll thì stale Pending chỉ bị retire khi có query/ensure lần sau, callback muộn vẫn xử lý Orphan/Replay); Admin cancel retire Pending tx chỉ trong transaction cancel hiện có; xóa session trong `MoMoReturn` failure không xóa cookie toàn bộ; test 7 fact real SQLite `MigrateAsync` + controller; PAYMENT-003/005 preserved.
