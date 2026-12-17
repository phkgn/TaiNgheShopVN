---
id: ISSUE-CATALOG-006
type: issue
severity: Low
status: open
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
