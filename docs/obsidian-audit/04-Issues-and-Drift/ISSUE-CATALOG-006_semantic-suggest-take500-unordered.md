---
id: ISSUE-CATALOG-006
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 2b26ac0
source_files:
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
tags:
  - audit/catalog
  - scaling/ranking
---

# ISSUE-CATALOG-006 — Semantic suggest chỉ xét 500 sản phẩm đầu tiên theo thứ tự không xác định

## Summary
[Verified] `SemanticSuggestService.SuggestAsync` nạp `_db.Products.Include(p => p.Variants).Take(500).ToListAsync()` không `OrderBy` và không `AsNoTracking`. Khi catalog > 500 sản phẩm, tập ứng viên bị cắt tùy tiện (SQLite thường theo rowid/Id tăng dần), nên sản phẩm thêm sau sẽ không bao giờ được semantic suggest; thứ tự còn phụ thuộc plan của DB.

## Severity rationale
Low: hiện seed ~100+ sản phẩm nên chưa chạm ngưỡng [Verified seed ~100; chưa đếm chính xác — Unverified ngưỡng vận hành], nhưng là lỗi thiết kế có sẵn sẽ biểu hiện khi catalog tăng; không gây crash.

## Evidence
- [Verified] `TaiNgheVN.Web/Services/SemanticSuggestService.cs` L28: `var products = await _db.Products.Include(p => p.Variants).Take(500).ToListAsync();` — không `OrderBy`, không `AsNoTracking`, nạp đủ cột (Description, TechSpecsJson) và Variants cho 500 dòng tại L30-38.
- [Verified] L44-57 scoring chỉ chạy trên `docs` = 500 dòng đó; L58 `Take(limit)`.
- [Verified] `ProductsApiController.Suggest` L77-89 và `SuggestController.Get` L13-29 đều dùng chung service → cả 2 API bị giới hạn.

## Expected vs Actual
- Expected: tập ứng viên xác định (ví dụ `AsNoTracking()` + projection cột cần thiết cho token hóa, hoặc `OrderBy(p => p.Id)` tường minh, hoặc lọc theo token/limit ở SQL) và không bỏ sót sản phẩm ngoài top 500.
- Actual: `Take(500)` không thứ tự → kết quả phụ thuộc thứ tự vật lý/rowid; sản phẩm Id > 500 (hoặc bị plan đổi thứ tự) không bao giờ xuất hiện.

## Failure scenario & impact
1. Catalog vượt 500 sản phẩm (hoặc DB bị VACUUM/plan thay đổi): sản phẩm mới thêm có tên khớp query không bao giờ xuất hiện trong `/api/suggest` dù không hết hàng.
2. Kết quả khác nhau giữa các lần restart/DB snapshot do không có `OrderBy`.
3. Hiệu năng: mỗi cache miss đọc 500 product kèm Variants + Description/TechSpecs vào RAM, tracking toàn bộ entity.

## Drift dimension
Edge cases / scalability + state determinism (ranking không xác định).

## Recommended fix
- Tối thiểu: `AsNoTracking()`, projection chỉ `Id, Name, Brand, ImageUrl, Price, SalePrice, SaleEndDate, Stock, Description, TechSpecsJson` + variants tối thiểu, và `OrderBy(p => p.Id)` (hoặc tiêu chí xác định).
- Tốt hơn: precompute/inverted index hoặc lọc ứng viên ở SQL theo token/limit thay vì cắt 500 tùy ý; có thể giữ top-N theo score sau khi lấy toàn bộ bản ghi gọn.

## Verification steps
1. Seed > 500 sản phẩm (hoặc unit test với DbContext giả lập chèn 501) → query token chỉ có ở sản phẩm thứ 501 phải trả kết quả.
2. Kiểm tra SQL sinh ra có `AS no_tracking` và cột cần thiết.
3. So sánh 2 lần chạy cùng query sau restart → cùng danh sách.

## Links
- Source rules: [[BR-CATALOG-04_semantic-suggest-live-search]]
- [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 12-14) · **fix_commit:** `2b26ac0` · **red_commit:** `e1efbe3` · **baseline:** `27117e9` (branch `fix-suggest-order`) · **integrator HEAD:** `04abf31`.
- **Root cause:** `SemanticSuggestService` lấy candidate bằng `_db.Products.Include(...).Take(500)` không `OrderBy` → chỉ xét 500 sản phẩm đầu tiên theo thứ tự DB bất định (sản phẩm sau bị bỏ), tie score phụ thuộc DB order, load thừa cột/navigation.
- **Fix tóm tắt:** bỏ `Take(500)`/tracked Include; dùng `AsNoTracking().OrderBy(p => p.Id).Select(projection)` chỉ các field scoring/giá/stock + variants subquery ordered `Id` (`Id, PriceType, Price, ExtraPrice, Stock`) → không LIMIT (bao phủ toàn bộ sản phẩm), deterministic; ranking `OrderByDescending(Score).ThenBy(Id)`; giữ `MaxLimit=12`/cache slice/cache key CATALOG-004, weighted TF CATALOG-005, price/stock/sale multipliers, DB-002 `EffectiveStock`.
- **Files changed (2):** `TaiNgheVN.Web/Services/SemanticSuggestService.cs`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG-006_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `e1efbe3` (chỉ thêm test file) — red proof bởi code inspection: baseline `Take(500)` unordered → 505-product test/SQL capture/tie order fail plausibly.
  - Targeted `AuditFix_ISSUE_CATALOG_006 + 005 + 004 + DB_002` (worktree) → 28/28 pass (5 test mới); catalog regression 73/73 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 777, Failed 0, Skipped 0, Total 777.
  - Integrator batch wave 12-14 (seq 656, HEAD `04abf31`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 923, Failed: 0, Skipped: 0, Total: 923`; 21 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 10 pending deploy migrations.
- **Gate confirmations:** prover-med-c PASS (seq 571) · critic-7 PASS (seq 575) · integrator-4 batch wave 12-14 PASS (seq 656) · coordinator duyệt (seq 657).
- **Residual (non-blocking):** bỏ cap 500 → query Products load toàn bộ sản phẩm mỗi lần cache fill (bounded bởi catalog size; cần theo dõi khi catalog lớn); projection reconstructed `Product` set default `ConcurrencyStamp`/`CreatedDate` in-memory (không persist; ChangeTracker rỗng có test); cache TTL 10 phút stale sau admin edit ([[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] vẫn open); candidate variants vẫn load subquery ordered; score ties giờ Id ascending (đổi nhẹ so với DB order cũ, deterministic).
