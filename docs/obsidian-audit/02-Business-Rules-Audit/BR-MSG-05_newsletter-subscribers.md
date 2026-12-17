---
id: BR-MSG-05
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Subscribers/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Controllers/DashboardController.cs
  - TaiNgheVN.Web/Views/Shared/_Layout.cshtml
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Core/Entities/Subscriber.cs
  - TaiNgheVN.Core/Utilities/CsvFormat.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/wwwroot/css/storefront.css
tags:
  - audit/msg
  - audit/business-rule
  - domain/newsletter
---

# BR-MSG-05 — Đăng ký nhận tin (newsletter) & quản trị subscriber

## Rule statement
- Khách gửi `POST /Home/Subscribe` (anti-forgery) với email; hệ thống trim + lowercase, validate định dạng, từ chối rỗng/không hợp lệ, chống trùng (case-normalized) và idempotent khi 2 request đồng thời (unique index + catch `DbUpdateException`).
- Email mới lưu `Subscriber { Email, SubscribedDate=UtcNow, IsActive=true }`; email trùng báo "đã đăng ký" (không tạo bản ghi mới).
- Admin/Manager: xem danh sách (mới nhất trước, tối đa 500), bật/tắt `IsActive`, xóa, xuất CSV các email đang active (escape formula injection).
- Dashboard đếm `TotalSubscribers` = số subscriber `IsActive == true`.

## Source of truth
`TaiNgheVN.Web/Controllers/HomeController.cs:74-108`, `TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs:9-49`, `TaiNgheVN.Core/Entities/Subscriber.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:201-207`.

## Cross-layer matrix
| Layer | Evidence | Ghi chú |
|---|---|---|
| UI | **Không có form nào** gọi `/Home/Subscribe` trong toàn bộ `Views/**`, partial, JS (grep `Subscribe|Newsletter` chỉ thấy `HomeController` + CSS `.newsletter-band` chưa dùng `storefront.css:1722-1804`). `_Layout.cshtml:166-177` chỉ render `TempData["Info"|"Success"|"Error"]`, không render `NewsletterSuccess`/`NewsletterError`. | [Verified] |
| FE | Không có JS submit newsletter; layout không có markup newsletter. | [Verified] |
| API/BE | `HomeController.cs:75-108`: `[HttpPost, ValidateAntiForgeryToken]`; validate `MailAddress.TryCreate` + `parsed.Address == normalized`; `normalized.Length > 254` reject; `AnyAsync(s => s.Email == normalized)`; insert + catch `DbUpdateException` → thông báo đã đăng ký. Không có policy rate-limit riêng (chỉ global 200 req/phút/IP — `Program.cs:77-86`). Admin `SubscribersController.cs:9-10` `[Authorize(Roles="Admin,Manager")]`; `Toggle`/`Delete` có `[HttpPost, ValidateAntiForgeryToken]`; `ExportCsv` GET trả file `subscribers.csv` (UTF-8 BOM) chỉ active, `CsvFormat.Escape` (`CsvFormat.cs:8-18`) chống formula injection. | [Verified] |
| DB | `Subscriber.cs:9-16`: `[Required]`, `[EmailAddress]`, `[StringLength(200)]`, `SubscribedDate=UtcNow`, `IsActive=true`; `AppDbContext.cs:202-207`: `IsRequired().HasMaxLength(200)`, unique index `Email`. Migration SQLite `TEXT maxLength:200` không được engine ép. | [Verified] |
| Demo/Seed | `DemoDataSeeder.cs:85-92,635-655` seed 18 email lowercase, `IsActive = i % 6 != 5`; `Program.cs:653-657` chỉ chạy Development. | [Verified] |

## Consistency verdict
**Chưa ổn ở lớp UI/BE [Verified]:**
- Endpoint public tồn tại nhưng **không có UI** và **TempData không bao giờ được hiển thị** → tính năng newsletter không thể dùng từ storefront, phản hồi lỗi/thành công vô hình → [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]].
- Giới hạn độ dài lệch: controller cho phép tới **254** ký tự trong khi model/DB khai báo **200** (`Subscriber.cs:11`, `AppDbContext.cs:205`) → [[ISSUE-MSG-010_subscriber-email-length-limit-drift]].
- Admin list `Take(500)` không phân trang/không báo tổng → [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]].
- `Toggle`/`Delete` không ghi `AuditLog` dù các mutation admin khác có dùng `AuditLogger` → [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]].
- CSV export an toàn formula injection [Verified].

## Gaps/edge cases
- Không có double opt-in (xác nhận qua email), không có link unsubscribe cho người nhận; admin chỉ tắt thủ công. Không có chức năng gửi newsletter thực tế trong code (chỉ thu thập + export CSV) — mô hình hiện tại là danh sách email [Verified].
- Không giới hạn tần suất riêng cho `/Home/Subscribe`; token anti-forgery lấy được từ `_Layout.cshtml:70` trên trang công khai → bot có thể spam 200 email/phút/IP.
- `catch (DbUpdateException)` bắt mọi lỗi DB (kể cả disk/I/O) và báo "đã đăng ký" — có thể che lỗi hạ tầng.
- `MailAddress.TryCreate` chấp nhận một số email dài 201–254 ký tự → lọt qua controller, lưu DB vượt khai báo.
- Seed data có `IsActive=false` cho `i % 6 == 5` (3 email) nên Dashboard `TotalSubscribers` (active) nhỏ hơn tổng số trong trang admin; hiển thị đúng ngữ nghĩa "đang nhận" (`DashboardController.cs:103`, `Subscribers/Index.cshtml:5,11`).
- Không tìm thấy form contact/booking nào trong repo (chỉ các trang tĩnh `Home/About|Faq|ShippingPolicy|ReturnPolicy|Privacy`) → không có gì để audit ở nhóm này [Verified].

## Linked issues
- [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]]
- [[ISSUE-MSG-010_subscriber-email-length-limit-drift]]
- [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]]
- [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]]

## Evidence
- `TaiNgheVN.Web/Controllers/HomeController.cs:74-108` [Verified]
- `TaiNgheVN.Web/Areas/Admin/Controllers/SubscribersController.cs:16-49` [Verified]
- `TaiNgheVN.Web/Views/Shared/_Layout.cshtml:70,166-177` [Verified]
- `TaiNgheVN.Core/Entities/Subscriber.cs:5-16` [Verified]
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:201-207` [Verified]
- `TaiNgheVN.Web/wwwroot/css/storefront.css:1722-1804` [Verified]
- `TaiNgheVN.Web/Data/DemoDataSeeder.cs:85-92,635-655` [Verified]
- `PROJECT_CONTEXT.md:704` (doc khai báo route) [Verified]

Links: [[BR-MSG-04_email-delivery-and-fallback]] · [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
