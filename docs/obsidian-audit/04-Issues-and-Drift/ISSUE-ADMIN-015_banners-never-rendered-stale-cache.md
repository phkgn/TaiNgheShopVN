---
id: ISSUE-ADMIN-015
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Models/HomeViewModel.cs
  - TaiNgheVN.Web/Views/Home/Index.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Banners/Index.cshtml
tags:
  - audit/admin
  - audit/issue
  - drift/business-logic
  - dimension/architecture
---

# ISSUE-ADMIN-015 — Banner admin không được render trên storefront, cache trang chủ không được invalidate

## Summary
`HomeController.Index` truy vấn banner active trong lịch, gán vào `HomeViewModel.Banners` và cache cả viewmodel 5 phút. Tuy nhiên **không file view/partial/JS nào render `Model.Banners`** (grep toàn bộ `*.cshtml` và `wwwroot` không có tham chiếu `Model.Banners`/`Model.Banners` loop; chỉ CSS class `.banner` và admin views). Vì vậy toàn bộ CRUD banner trong admin (tạo/sửa/xóa/bật-tắt/upload ảnh) không có tác dụng hiển thị nào trên trang chủ; ngoài ra `BannersController` không xóa cache `home:index:v1`, nên kể cả khi bổ sung render, thay đổi admin sẽ bị trễ tới 5 phút.

## Severity rationale
**Medium** — chức năng back-office "Banner" là dead path phía người dùng (admin tạo banner tưởng thành công nhưng storefront không thay đổi); không sai dữ liệu, nhưng lỗi nghiệp vụ/UX rõ rệt và niềm tin vào admin panel.

## Evidence
- `TaiNgheVN.Web/Controllers/HomeController.cs:50-53` — query `Banners.Where(b => b.IsActive && (StartDate == null || <= UtcNow) && (EndDate == null || > UtcNow)).OrderBy(SortOrder)` [Verified].
- `:59-66` — gán `Banners = banners` vào `HomeViewModel`, cache bằng `_cache.Set(HomeCacheKey, cached, TimeSpan.FromMinutes(5))` (`HomeCacheKey = "home:index:v1"` `:18`) [Verified].
- `TaiNgheVN.Web/Models/HomeViewModel.cs:9` — `public IEnumerable<Banner> Banners { get; set; } = [];` [Verified].
- `TaiNgheVN.Web/Views/Home/Index.cshtml` — không có `Model.Banners` (grep toàn bộ `Views/**/*.cshtml` chỉ thấy `Banners` trong `Areas/Admin/Views/Banners/*` và `_AdminLayout.cshtml` link) [Verified].
- `wwwroot/**/*.js,*.css` — chỉ có CSS `.banner*`, không có JS dùng dữ liệu banner [Verified].
- `TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs:11-137` — inject chỉ `AppDbContext`, `IFileStorageService` (không có `IMemoryCache`); Create/Edit/Delete/ToggleActive không evict cache [Verified].
- `Program.cs:210,232` — `AddMemoryCache()` (IMemoryCache có sẵn để dùng) [Verified].
- `Views/Banners/Index.cshtml` hiển thị "N banner — M đang bật/ẩn" như thể storefront dùng [Verified].

## Expected vs Actual
- **Expected:** banner active + trong khoảng ngày + sort order hiển thị trên trang chủ (hero/slider); admin sửa/tạo/xóa/bật tắt → cache trang chủ bị xóa/refresh để thấy thay đổi ngay (hoặc TTL ngắn có chủ đích + thông báo).
- **Actual:** `HomeViewModel.Banners` được nạp + cache nhưng bị bỏ qua khi render; storefront không bao giờ hiển thị banner; admin CRUD không ảnh hưởng gì và không invalidate cache.

## Failure scenario & impact
1. Marketing tạo banner "Flash Sale 31/12" trong `/Admin/Banners`, upload ảnh, bật active, thấy "Thêm banner thành công!".
2. Mở trang chủ → không có banner nào; kiểm tra HTML không có ảnh/tiêu đề banner.
3. Đội marketing tưởng lỗi upload/cache, thử lại nhiều lần; tính năng quảng bá không hoạt động; dữ liệu banner/ảnh vẫn chiếm chỗ.

## Drift dimension
Architecture/SSOT (dữ liệu được nạp nhưng consumer không tồn tại; dead read path) + cross-layer UI/BE (admin CRUD vs storefront view) + state sync (cache).

## Recommended fix
- Bổ sung partial/section banner trong `Views/Home/Index.cshtml` (hoặc `Views/Shared/_Layout.cshtml`) render `Model.Banners`: ảnh, title, subtitle, link (validate scheme `https?` hoặc đường dẫn nội bộ để tránh `javascript:`); carousel/slider dùng CSS hiện có hoặc JS đơn giản; accessible alt/aria.
- Invalidate cache: inject `IMemoryCache` vào `BannersController` và `_cache.Remove("home:index:v1")` sau mỗi mutation; tốt hơn tạo `IHomeCache`/constant dùng chung thay vì chuỗi trùng ở `HomeController` và admin.
- Nếu quyết định không dùng banner storefront: gỡ menu/controller/CRUD để tránh dead feature; cập nhật tài liệu.
- Test: gọi HomeController với banner seed → view chứa title; sau mutation cache bị remove.

## Verification steps
1. Seed 1 banner active, không giới hạn ngày, có ảnh.
2. Request `GET /` → HTML có `<img ...>`/title banner đúng.
3. Tạo banner mới active, title "TEST123" trong admin → request `GET /` ngay sau đó thấy "TEST123" (cache đã bị xóa) — không cần chờ 5 phút.
4. Tắt banner → biến mất khỏi trang chủ ngay.

## Links
- Source rule: [[BR-ADMIN-08_banner-management-and-display]]
- Related: [[ISSUE-ADMIN-016_banner-schedule-validation-tz]], [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]
