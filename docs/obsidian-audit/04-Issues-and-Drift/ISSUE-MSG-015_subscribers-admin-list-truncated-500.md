---
id: ISSUE-MSG-015
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Subscribers/Index.cshtml
tags:
  - audit/msg
  - audit/issue
  - dimension/edge-cases
  - dimension/cross-layer-contract
---

# ISSUE-MSG-015 — Danh sách `/Admin/Subscribers` cắt im lặng ở 500 bản ghi, số liệu header và CSV xuất không khớp

## Summary
`SubscribersController.Index` lấy `OrderByDescending(Id).Take(500)` không phân trang và không thông báo đã cắt. View tính `Model.Count` / `activeCount` từ tập 500 nên hiển thị "N email — M đang nhận" như thể là tổng; trong khi `ExportCsv` xuất **toàn bộ** subscriber active (không giới hạn 500) → số lượng trong UI và file CSV lệch nhau khi tổng > 500; subscriber thứ 501 trở đi vô hình và không thể toggle/delete từ UI.

## Severity rationale
**Low** — chỉ lộ khi tổng subscriber > 500; không sai dữ liệu ghi (chỉ đọc/xuất), nhưng gây hiểu nhầm vận hành và không quản trị được bản ghi cũ.

## Evidence
- `TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs:18` — `_db.Subscribers.OrderByDescending(s => s.Id).Take(500).ToListAsync()` [Verified].
- `:42-49` — `ExportCsv()` query `_db.Subscribers.Where(s => s.IsActive).Select(s => s.Email).ToListAsync()` không `Take` → đầy đủ [Verified].
- `TaiNgheVN.Web/Areas/Admin/Views/Subscribers/Index.cshtml:5,11` — `activeCount = Model.Count(s => s.IsActive)`; header `@Model.Count email — @activeCount đang nhận`; `:23-24` badge đang nhận/đã tắt tính trên Model 500 [Verified].
- View không có phân trang, tìm kiếm hay cảnh báo "chỉ hiển thị 500 mới nhất" [Verified].
- `DashboardController.cs:103` đếm `TotalSubscribers = await _db.Subscribers.CountAsync(s => s.IsActive)` toàn bộ → badge Dashboard có thể lớn hơn `activeCount` ở trang Subscribers khi >500 bản ghi [Verified].

## Expected vs Actual
- **Expected:** danh sách admin có phân trang/tìm kiếm (hoặc ít nhất hiển thị tổng thật từ DB và cảnh báo giới hạn); số liệu header khớp tổng DB và CSV; bản ghi cũ vẫn truy cập được.
- **Actual:** im lặng chỉ lấy 500 mới nhất, header/badge coi như tổng; CSV xuất đủ; bản ghi >500 không quản trị được từ UI.

## Failure scenario & impact
1. Sau chiến dịch newsletter, DB có 800 subscriber (700 active).
2. `/Admin/Subscribers` hiển thị "500 email — 437 đang nhận"; Dashboard hiển thị "700 người đăng ký" → admin thấy mâu thuẫn không rõ nguyên nhân.
3. Admin bấm "Xuất CSV" nhận file 700 email, nhiều hơn số hiển thị; 300 subscriber cũ nhất không thể xem/tắt/xóa qua giao diện.

## Drift dimension
Cross-layer contract/edge cases (UI count vs DB count vs ExportCsv) + data access pagination.

## Recommended fix
- Thêm phân trang (`page`, `pageSize`) + tổng count thật (`CountAsync`/`CountAsync(IsActive)`), hiển thị tổng từ DB; thêm ô tìm kiếm theo email.
- Nếu giữ `Take(500)`, hiển thị cảnh báo "đang hiển thị 500/N" và dùng count toàn cục cho header/badge.
- Đồng bộ phạm vi export với bộ lọc UI (hoặc ghi rõ CSV xuất tất cả active).

## Verification steps
1. Seed >500 subscriber (ví dụ 520, 510 active) → header/badge hiển thị tổng thật (520/510), có phân trang hoặc cảnh báo; subscriber cũ nhất vẫn xem/toggle/delete được.
2. Export CSV → số dòng khớp tổng active (510) và khớp số liệu UI.
3. Với <500 bản ghi → hành vi hiện tại không đổi.

## Links
- Source rule: [[BR-MSG-05_newsletter-subscribers]]
- Related: [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]], [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
