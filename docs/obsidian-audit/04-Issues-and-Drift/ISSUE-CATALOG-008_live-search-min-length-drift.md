---
id: ISSUE-CATALOG-008
type: issue
severity: Low
status: open
source_files:
  - TaiNgheVN.Web/wwwroot/js/site.js
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/SuggestController.cs
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
tags:
  - audit/catalog
  - drift/contract
  - ui-ux
---

# ISSUE-CATALOG-008 — Live search FE kích hoạt từ 1 ký tự nhưng cả 2 API yêu cầu tối thiểu 2 ký tự

## Summary
[Verified] `site.js` gửi request live search khi query dài từ 1 ký tự (`q.length >= 1` / chỉ return khi `< 1`), trong khi `ProductsController.SearchSuggest` và `SemanticSuggestService.SuggestAsync` đều trả rỗng nếu query `< 2` ký tự. Kết quả: gõ 1 ký tự luôn hiển thị "Không tìm thấy" kèm lời nhắc Enter, dù hành vi đúng là chờ thêm ký tự.

## Severity rationale
Low: chỉ là UX/contract drift nhẹ, không lỗi dữ liệu; gây cảm giác tìm kiếm hỏng và tốn request không cần thiết (2 fetch cho mỗi ký tự đầu).

## Evidence
- [Verified] `TaiNgheVN.Web/wwwroot/js/site.js` L271-285 `expandSearch` gọi `triggerSearch(q)` khi `q.length >= 1`; L301-304 `if (query.length < 1) { renderQuickChips(); return; }`.
- [Verified] Cùng file L312-313: `fetch('/Products/SearchSuggest?q=...&limit=6')` và `fetch('/api/suggest?q=...&limit=6')` được gọi cho query 1 ký tự.
- [Verified] Cùng file L322-324: khi `merged.length === 0` hiển thị `Không tìm thấy "<query>". Nhấn Enter để tìm nâng cao.` → thông báo sai bản chất (dịch vụ không tìm vì chưa đủ 2 ký tự).
- [Verified] `TaiNgheVN.Web/Controllers/ProductsController.cs` L533-534 `if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2) return Json(new List<object>());`.
- [Verified] `TaiNgheVN.Web/Controllers/SuggestController.cs` L14-16 gọi `SemanticSuggestService.SuggestAsync`; `TaiNgheVN.Web/Services/SemanticSuggestService.cs` L19-20 `if (q.Length < 2) return new();`.

## Expected vs Actual
- Expected: FE và BE thống nhất ngưỡng tối thiểu (chờ ≥2 ký tự trước khi gọi API, hoặc BE chấp nhận 1 ký tự nếu muốn instant search) và thông báo trạng thái đúng ("Nhập thêm 1 ký tự...").
- Actual: FE gửi từ 1 ký tự; BE trả `[]`; UI báo "Không tìm thấy".

## Failure scenario & impact
1. User gõ "s" → sau 160ms gọi 2 API, cả hai trả `[]`, dropdown hiện "Không tìm thấy “s”" + nút xem tất cả; user tưởng catalog không có sản phẩm bắt đầu bằng "s" cho đến khi gõ tiếp.
2. 2 request vô ích cho mỗi query 1 ký tự (gõ nhanh có thể 1-2 request) → áp lực rate limit global 200 req/phút/IP (`Program.cs` L77-86) trên mạng chung.

## Drift dimension
Cross-layer contract drift UI/FE ↔ BE validation threshold.

## Recommended fix
- Thống nhất hằng số `minQueryLength = 2` dùng ở cả FE (chờ đủ 2 ký tự mới gọi, hiển thị gợi ý tĩnh/chips) và BE.
- Nếu muốn instant 1 ký tự: bỏ ngưỡng `<2` ở cả SQL SearchSuggest và Semantic (cẩn thận độ nhiễu), cập nhật test.

## Verification steps
1. Mở trang chủ, gõ 1 ký tự "s": dropdown phải hiển thị trạng thái "Nhập thêm ký tự" hoặc chips, không gọi API (kiểm tra Network tab).
2. Gõ ≥2 ký tự: cả 2 API được gọi và kết quả hiển thị bình thường.

## Links
- Source rules: [[BR-CATALOG-04_semantic-suggest-live-search]], [[BR-CATALOG-03_catalog-search-filter-pagination]]
- [[00-Audit-Dashboard]]
