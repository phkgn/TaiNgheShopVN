---
id: ISSUE-MSG-007
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-18
fixed_commit: 5b6a178
source_files:
  - TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml
  - TaiNgheVN.Web/Hubs/AdminHub.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/state-sync
  - dimension/edge-cases
---

# ISSUE-MSG-007 — Chuông thông báo Admin chỉ cập nhật qua SignalR, không có polling fallback

## Summary
`_AdminLayout.cshtml` chỉ gọi `refreshNotifications()` một lần khi DOMContentLoaded và khi nhận sự kiện `NewOrder`/`NotificationsRead` từ `/hubs/admin`. Nếu SignalR không kết nối được (`typeof signalR === 'undefined'`, CDN bị chặn, hub trả 404/401, mạng nội bộ chặn WebSocket, retry thất bại), chuông thông báo đơn mới **không bao giờ tự cập nhật** cho đến khi admin F5. Khác với chat có polling 5–6s dự phòng (`wwwroot/js/chat.js:80-91`, `Areas/Admin/Views/Chat/Index.cshtml:153-162`).

## Severity rationale
**Medium** — admin có thể bỏ lỡ đơn mới cho tới khi reload; không mất dữ liệu (đơn vẫn trong `/Admin/Orders`), nhưng làm chậm xử lý đơn. Không Critical vì fallback là kênh realtime, API `GetUnreadNotifications` vẫn hoạt động khi gọi tay.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml:232-233` — `if (typeof signalR === 'undefined') return;` → không có kênh thay thế [Verified].
- `:288-297` — chỉ bind `connection.on('NewOrder', ... refreshNotifications())`, `connection.on('NotificationsRead', refreshNotifications)`; `refreshNotifications()` gọi một lần ở dòng 294; `connection.start()` catch chỉ hẹn retry 5s, không gọi refresh định kỳ [Verified].
- `wwwroot/js/chat.js:79-91` và `Areas/Admin/Views/Chat/Index.cshtml:152-162` — chat có polling dự phòng (chứng minh pattern đã được áp dụng ở nơi khác) [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/OrdersController.cs:188-217` — `GetUnreadNotifications` sẵn sàng trả JSON danh sách đơn chưa đọc (15 mới nhất), cache-control no-store [Verified].
- `TaiNgheVN.Web/Hubs/AdminHub.cs:10-17` — hub yêu cầu role Admin/Manager; `SecurityGuards.cs:35-42` trả 404 cho non-staff [Verified].

## Expected vs Actual
- **Expected:** chuông thông báo luôn đồng bộ trong vòng vài giây kể cả khi SignalR unavailable (polling định kỳ `GetUnreadNotifications` khi disconnected hoặc luôn định kỳ như chat).
- **Actual:** khi SignalR rớt/CDN lỗi, badge/dropdown giữ nguyên trạng thái cũ (có thể 0) vô thời hạn.

## Failure scenario & impact
1. Admin mở `/Admin/Dashboard`; mạng công ty chặn CDN `cdnjs.cloudflare.com` → `signalR` undefined → layout `return` sớm; hoặc hub connection lỗi.
2. Khách đặt đơn mới → `CheckoutController.NotifyAdminNewOrderAsync` gửi `NewOrder` vào group `"Admins"` (không có ai nhận).
3. Admin không thấy toast, badge vẫn 0 dù `Orders.IsReadByAdmin=false`; chỉ phát hiện khi mở `/Admin/Orders` hoặc F5.
4. Timeout xử lý đơn mới tăng.

## Drift dimension
State sync/realtime reliability + edge cases (external CDN dependency, hub unavailable).

## Recommended fix
- Thêm polling fallback: khi `!conn || conn.state !== Connected` (hoặc khi `signalR` undefined) gọi `refreshNotifications()` mỗi 10–15s; có thể dùng `document.visibilitychange` để refresh khi tab active lại.
- Không `return` sớm trước khi đăng ký polling; đảm bảo `refreshNotifications` xử lý lỗi fetch (hiện không có `.catch`, lỗi mạng có thể bỏ qua im lặng).
- Cân nhắc trả tổng unread thực tế thay vì giới hạn 15 phần tử.

## Verification steps
1. Chặn `/hubs/admin` (hoặc set `signalR` undefined) và mở trang admin → chờ 10–15s → `GetUnreadNotifications` được gọi định kỳ, badge cập nhật.
2. Tạo đơn mới từ tài khoản khách khi SignalR fails → badge tăng không cần F5.
3. Với SignalR hoạt động → vẫn nhận toast ngay và polling không gây spam request quá mức.

## Links
- Source rule: [[BR-MSG-03_admin-realtime-notifications]]
- Related: [[ISSUE-MSG-008_admin-chat-markread-signalr-only]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (wave 10) · **fix_commit:** `5b6a178` · **red_commit:** `6020454` · **baseline:** `e81a3ea` (branch `fix/adminhub-poll`, worktree `fix-adminhub-poll`) · **merge HEAD:** `6725c96`.
- **Root cause:** Script trong `_AdminLayout.cshtml` `return` sớm khi `typeof signalR === 'undefined'` (CDN fail/offline) và không có polling/visibility refresh → admin bell không cập nhật khi SignalR unavailable; mark-read không refresh lại bell; `orderId` chưa validate trước khi nội suy.
- **Fix tóm tắt:** bỏ early return; `refreshNotifications()` chạy ngay + `setInterval` 12s (skip khi `document.hidden`, chỉ refresh khi `!isHubConnected()`) + `visibilitychange` refresh; polling tiếp tục khi SignalR vắng hoặc state != Connected; `startConnection` chỉ start khi connection tồn tại & `Disconnected`, retry 5s có guard; `onreconnected`/start-resolved refresh; `refreshNotifications` dùng `cache:no-store`, check `r.ok` + JSON + `Array.isArray`, catch giữ UI cũ, `refreshInFlight`/`refreshQueued` coalescing; `renderNotifications` giữ `escapeHtml` + coerces `orderId` thành finite positive Number trước khi nội suy `href/onclick`, badge qua `textContent`; `MarkAsRead`/`MarkAllAsRead` check `r.ok`, refresh bell sau success, giữ CSRF header + POST; server `AdminHub`/`OrdersController` giữ nguyên (đã đúng, test guard).
- **Files changed (2):** `TaiNgheVN.Web/Areas/Admin/Views/Shared/_AdminLayout.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE_MSG-007_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `6020454` (chỉ thêm test file) — red proof bởi code inspection: baseline early-return khi signalR undefined, thiếu setInterval/visibility/onreconnected/coalescing/orderId validation/mark-read refresh → JS contract tests fail; 3 server tests pass baseline như guards.
  - Targeted `AuditFix_ISSUE_MSG_007` (worktree, real controller/hub SQLite `MigrateAsync` + fake clients + JS source contract) → Total 10, Passed 10, Failed 0, Skipped 0; `node --check` inline script EXIT 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 683, Failed 0, Skipped 0, Total 683; không migration/model change.
  - Integrator wave 10 (seq 521, HEAD `6725c96`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 736, Failed: 0, Skipped: 0, Total: 736` (+63 từ wave 9); 19 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; Web DB 11 applied + 8 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS (seq 500) · critic-7 PASS (seq 503) · integrator-4 wave 10 PASS (seq 521) · coordinator duyệt (seq 522).
- **Residual (non-blocking):** JS DOM behavior verify static + `node --check`, không browser/Playwright; khi hub báo Connected không poll định kỳ (dựa SignalR reconnect events — by design); badge vẫn cap theo `data.length` (API latest 15 pending unread, tổng unread thật chưa implement — pre-existing contract); click notification chạy async `markAsRead` rồi navigate nên POST có thể bị ngắt (pre-existing); retry 5s cố định không backoff; `startConnection` guard `state !== Disconnected` không retry khi Connecting (dựa start() rejection, giữ behavior cũ); polling pause khi `document.hidden` (by design; `visibilitychange` bắt kịp khi quay lại tab); mark-read/refresh lỗi giữ UI cũ im lặng (poll sau retry); visibility refresh chạy cả khi hub connected (1 request thêm khi focus tab, không đáng kể).
