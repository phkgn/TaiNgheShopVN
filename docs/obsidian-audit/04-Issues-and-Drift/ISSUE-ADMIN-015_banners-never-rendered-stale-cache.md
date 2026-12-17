---
id: ISSUE-ADMIN-015
type: issue
severity: Medium
status: fixed
fixed_at: 2026-12-17
fixed_commit: 2115e03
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

## Fix Verification
- **Status:** fixed (wave 7B) · **fix_commit:** `2115e03` · **red_commit:** `c0e605e` · **baseline:** `b3b2261` (branch `fix/banners-home`, worktree `fix-banners-home`) · **merge HEAD:** `a1c3bd6`.
- **Root cause:** `HomeController` load/cache banner active vào `HomeViewModel.Banners` nhưng `Views/Home/Index.cshtml` không render `Model.Banners`; `BannersController` Create/Edit/Delete/ToggleActive không evict cache `home:index:v1` nên thay đổi admin không xuất hiện hoặc stale tới 5 phút; chưa có guard link-scheme khi render href banner.
- **Fix tóm tắt:** thêm `HomeCache.IndexKey` + `HomeCache.Invalidate` dùng chung cho `HomeController` và cả 4 mutation actions của `BannersController` (gọi sau `SaveChangesAsync` thành công); render banner active/in-window trong `Home/Index` (image/title/subtitle/CTA tùy chọn) bằng CSS `.banner-*` sẵn có, Razor encode; thêm `HomeViewModel.SafeBannerLink` chỉ cho phép root-relative `/...` (không `//`, `/\`) và `http(s)` (reject `javascript:`, `data:`, control chars); giữ nguyên schedule filter/`OrderBy(SortOrder)`, auth `[Authorize(Roles="Admin")]` + antiforgery.
- **Files changed (6):** `TaiNgheVN.Web/Services/HomeCache.cs` (mới), `TaiNgheVN.Web/Controllers/HomeController.cs`, `TaiNgheVN.Web/Models/HomeViewModel.cs`, `TaiNgheVN.Web/Views/Home/Index.cshtml`, `TaiNgheVN.Web/Areas/Admin/Controllers/BannersController.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-ADMIN-015_Tests.cs` (mới, chỉ ở red commit).
- **Commands + raw result:**
  - Red `c0e605e` (chỉ thêm test file) — targeted `AuditFix_ISSUE_ADMIN_015_Tests` → Total 7, Passed 1, **Failed 6** (raw: view "Not found: Model.Banners"; Create/Edit/Delete/Toggle "must evict the cached home page entry."; `BannerLinkSanitizer` Assert.NotNull fail; 1 schedule/order characterization pass).
  - Targeted (worktree) → Total 7, Passed 7, Failed 0, Skipped 0.
  - Pre-integration full `dotnet test TaiNgheVN.sln` (worktree) → Passed 465, Failed 0, Skipped 0, Total 465 (+7 từ 458); không migration/model change.
  - Integrator wave 7B (seq 312, HEAD `a1c3bd6`): build succeeded 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 505, Failed: 0, Skipped: 0, Total: 505`; 15 migrations coherent; `has-pending-model-changes` EXIT 0.
- **Gate confirmations:** prover-med-a PASS (seq 297) · critic-7 PASS (seq 302) · integrator-4 wave 7B PASS (seq 312) · coordinator duyệt (seq 313).
- **Residual (non-blocking):** read-set race kinh điển — request Home đọc DB trước mutation có thể repopulate snapshot cũ sau `Invalidate` (stale tối đa 5 phút TTL); banner bắt đầu/hết hạn theo lịch chỉ phản ánh sau TTL 5 phút trừ khi có admin mutation; view chỉ test source-text + build-time Razor compile (không render Razor E2E); sanitizer chưa normalize percent-encoded/backslash biến thể (vd `/%5cevil` vẫn là same-origin path, low risk) và dựa vào Razor encoding; cache in-process `IMemoryCache` (multi-instance stale tối đa 5 phút theo thiết kế); [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] và [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]] vẫn open (ngoài scope).
