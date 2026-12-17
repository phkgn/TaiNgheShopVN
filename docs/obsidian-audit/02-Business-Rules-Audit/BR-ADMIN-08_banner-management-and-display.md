---
id: BR-ADMIN-08
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Core/Entities/Banner.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Models/HomeViewModel.cs
  - TaiNgheVN.Web/Views/Home/Index.cshtml
  - TaiNgheVN.Web/Services/UploadValidator.cs
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Create.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Edit.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Index.cshtml
tags:
  - audit/admin
  - audit/business-rule
  - area/banners
---

# BR-ADMIN-08 — Vòng đời banner admin & hiển thị storefront

## Rule statement
Admin quản lý banner (chỉ role `Admin`) phải:
- Lưu ảnh hợp lệ (JPG/PNG/GIF/WebP ≤5MB), thay/xóa file đồng bộ với DB (không mất ảnh khi DB lỗi, không để file mồ côi).
- Kiểm tra lịch: `StartDate <= EndDate` (nếu cả hai có), khoảng ngày hiểu theo ngày địa phương VN.
- Banner `IsActive=true` trong khoảng thời gian phải thực sự xuất hiện trên storefront; thay đổi từ admin phải có hiệu lực mà không bị cache cũ.
- Xóa banner phải dọn file ảnh sau khi DB xác nhận thành công.

## Source of truth
- `BannersController`: `[Authorize(Roles="Admin")]` L11–12; `Index` L24–28; `TrySaveUploadAsync` L32–52; `Create` L55–70; `Edit` L80–112; `Delete` L115–127; `ToggleActive` L130–137.
- `Core/Entities/Banner.cs` L25–26 (`StartDate`, `EndDate` nullable, không validation).
- `HomeController` L50–53 (lọc active + khoảng ngày theo `DateTime.UtcNow`), L59–66 (cache `HomeViewModel` 5 phút).
- `Models/HomeViewModel.cs` L9 `Banners`.
- `Views/Home/Index.cshtml` (không thấy tham chiếu `Model.Banners` — grep toàn bộ `Views/**/*.cshtml` không match).

## Cross-layer matrix
| Layer | Evidence | Hành vi |
|---|---|---|
| UI | `Views/Banners/Create.cshtml` L~44–70: `imageFile` có `required`, `type=date` cho Start/End; `Edit.cshtml` cho phép bỏ trống ảnh; `Index.cshtml` liệt kê + toggle + delete | Client yêu cầu ảnh khi tạo; không validate Start<=End. |
| FE | Không có JS kiểm tra ngày | Dựa vào HTML5 date. |
| API | Không có API banner | n/a |
| BE | `BannersController.Create` L57–67: `ModelState` rồi upload (nếu có) → `Add` → `SaveChanges`; không bắt buộc ảnh; `Edit` L96–109 upload mới → **xóa file cũ L104–105** → `SaveChanges` L109; `Delete` L120–124 **xóa file trước** rồi `Remove+SaveChanges`; không kiểm tra Start/End. `HomeController` L50–53 lọc `IsActive && StartDate <= UtcNow && EndDate > UtcNow` | Không có ràng buộc lịch; thao tác file ngoài transaction DB. |
| DB | `AppDbContext` Banner: `Title` max 200, `Subtitle` 500, `LinkUrl` 500; `StartDate/EndDate` nullable | Không CHECK `StartDate <= EndDate`. |

## Consistency verdict
- **[Verified] Nhất quán upload:** controller dùng `UploadValidator.Validate` (L34) trước khi lưu qua `IFileStorageService` thư mục `"banners"` (L43–45); lỗi `ArgumentException` → ModelState (L47–50). Ảnh mới lỗi thì không lưu DB. (Validation chi tiết thuộc BR-CATALOG-05; ở đây chỉ xác nhận có gọi chung validator.)
- **[Verified] Drift storefront nghiêm trọng:** `HomeController` nạp `Banners` vào `HomeViewModel` nhưng không template/partial/JS nào render `Model.Banners` → banner admin tạo không bao giờ hiển thị; thêm nữa cache 5 phút (L66) không invalidated khi admin sửa → [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]].
- **[Verified] Thiếu validate lịch:** Create/Edit không kiểm tra `StartDate <= EndDate`, không validate ngày quá khứ; `HomeController` so sánh `DateTime.UtcNow` với date-only Unspecified (00:00) → cửa sổ hiển thị lệch 7 giờ (VN) → [[ISSUE-ADMIN-016_banner-schedule-validation-tz]].
- **[Verified] File/DB không nguyên tử:** Edit xóa ảnh cũ trước `SaveChanges`; Delete xóa file trước khi xóa row; Create lưu file trước khi `Add/SaveChanges` → [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]].
- **[Verified] Quyền:** cả controller chỉ `Admin` (L12); không có action-level khác. UI menu Banners nằm trong `_AdminLayout` (chỉ Admin truy cập được controller) — thống nhất.

## Gaps/edge cases
- `Banner.ImageUrl` không bắt buộc phía BE (Create vẫn tạo banner không ảnh nếu POST thiếu file, dù UI `required`); banner không ảnh có thể vẫn hợp lệ logic (Home hiển thị text) nếu view render — hiện chưa render.
- `LinkUrl` không validate scheme; khi render `<a href="@b.LinkUrl">` sẽ cho phép `javascript:` nếu admin nhập (admin-only, stored XSS tự gây; cần cho phép `/...` hoặc `https://`).
- `ToggleActive` không kiểm tra `EndDate` đã qua; bật lại banner hết hạn vẫn bị HomeController lọc (nếu render).
- `BannersController.Index` không phân trang; số banner thường nhỏ.
- `Banner` edit view có hidden `ImageUrl` nhưng controller không dùng (lấy `existing.ImageUrl`) — an toàn.
- Không ghi `AuditLog` cho banner CRUD (xem BR-ADMIN-07 / ISSUE-ADMIN-014).

## Linked issues
- [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]]
- [[ISSUE-ADMIN-016_banner-schedule-validation-tz]]
- [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]]

## Evidence
- `BannersController.cs` L11–12, 24–28, 32–52, 55–70, 80–112, 115–127, 130–137.
- `Core/Entities/Banner.cs` L19–26.
- `HomeController.cs` L50–53, 56–66.
- `HomeViewModel.cs` L9; `Views/Home/Index.cshtml` (absence of `Model.Banners`).
- `Views/Banners/Create.cshtml` (imageFile required), `Edit.cshtml`, `Index.cshtml`.
