---
id: ISSUE-CATALOG-008
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 250be37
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

## Fix Verification
- **Status:** fixed (batch wave 15-16) · **fix_commit:** `250be37` · **red_commit:** `abc9e48` · **baseline:** `1c0f4e2` (branch `fix/suggest-length`) · **integrator HEAD:** `92e854a`.
- **Root cause:** min-length live search lệch giữa FE (`site.js` debounce/fetch cho 1 ký tự) và BE (`SemanticSuggestService`/`SearchSuggest`/controllers) → request lãng phí/không nhất quán, FE không có trạng thái "nhập thêm ký tự"; các endpoint trả khác nhau với query <2 ký tự.
- **Fix tóm tắt:** BE SSOT `SemanticSuggestService.MinQueryLength=2`: `SuggestAsync` trim rồi trả rỗng (không cache/DB query) nếu length <2 hoặc limit<=0; `ProductsController.SearchSuggest` dùng shared const và trả rỗng trước cache/DB; `SuggestController`/`ProductsApiController` delegate; FE `site.js` `minSearchQueryLength=2`: abort in-flight + clear timeout, query 0 → quick chips, query <2 → hiện "Nhập thêm ký tự để tìm kiếm…" + chips, không fetch/setTimeout; ≥2 debounce 160 fetch cả 2 endpoint; giữ cache/limit/weights CATALOG-004/005.
- **Files changed (6):** `TaiNgheVN.Web/Services/SemanticSuggestService.cs`, `TaiNgheVN.Web/Controllers/ProductsController.cs`, `TaiNgheVN.Web/Controllers/SuggestController.cs`, `TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs`, `TaiNgheVN.Web/wwwroot/js/site.js`, `TaiNgheVN.Tests/AuditFix_ISSUE-CATALOG_008_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `abc9e48` (chỉ thêm test file) — red proof bởi code inspection: baseline không có `MinQueryLength`/FE state → 5 test fail plausibly; `node --check site.js` EXIT 0; HEAD → 5/5 pass.
  - Targeted `AuditFix_ISSUE_CATALOG_008` (worktree, real SQLite `MigrateAsync` + reader counter) → Total 5, Passed 5, Failed 0, Skipped 0; related 43/43 pass; branch full `dotnet test TaiNgheVN.sln` → Passed 952, Failed 0, Skipped 0, Total 952; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 15-16 (seq 723, HEAD `92e854a`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1003, Failed: 0, Skipped: 0, Total: 1003` (+80); 22 migrations coherent; `has-pending-model-changes` EXIT 0; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 702) · critic-7 PASS (seq 711) · integrator-4 batch wave 15-16 PASS (seq 723) · coordinator duyệt (seq 724).
- **Residual (non-blocking):** FE test static + `node --check`, không browser E2E; ngưỡng 2 là const cả 2 phía; query <2 (vd "a") trả empty không gợi ý gần đúng; `site.js` abort/timeout logic cần QA tay trên UI; `ProductsController.SearchSuggest`/SuggestController/API docs comment cập nhật; không đổi ranking/cache TTL 10 phút (CATALOG-016 vẫn open).
