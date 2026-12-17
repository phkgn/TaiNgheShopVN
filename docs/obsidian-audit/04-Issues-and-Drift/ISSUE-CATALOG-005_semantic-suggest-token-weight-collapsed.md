---
id: ISSUE-CATALOG-005
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
  - TaiNgheVN.Web/Services/VietnameseText.cs
tags:
  - audit/catalog
  - logic/ranking
---

# ISSUE-CATALOG-005 — Trọng số `Name^3 + Brand^2` bị `HashSet` triệt tiêu trong semantic suggest

## Summary
[Verified] `SemanticSuggestService` tuyên bố TF-IDF `Name^3 + Brand^2 + Desc + Specs` nhưng lại đưa các token lặp vào `HashSet<string>`, nên `Name x3` và `Brand x2` bị gộp còn 1 lần; tần suất xuất hiện cũng không được đếm (chỉ `Contains`). Ranking thực tế là Boolean match có trọng số IDF, không phải TF-IDF/weighted như thiết kế.

## Severity rationale
Medium: không gây hỏng dữ liệu/500 nhưng làm sai thứ hạng gợi ý/autocomplete (sản phẩm khớp tên bị xếp ngang sản phẩm chỉ khớp mô tả/spec); contract trong chính comment class và biến `score` trở nên sai lệch, ảnh hưởng chuyển đổi/tìm kiếm.

## Evidence
- [Verified] `TaiNgheVN.Web/Services/SemanticSuggestService.cs` L9 comment: "TF-IDF trên Name^3 + Brand^2 + Desc + Specs".
- [Verified] Cùng file L30-38: `Tokens = new HashSet<string>(VietnameseText.Tokens(p.Name).SelectMany(t => new[] { t, t, t }) ... Concat(Tokens(p.Brand).SelectMany(t => new[] { t, t })).Concat(Tokens(p.Description)).Concat(Tokens(p.TechSpecsJson)))`.
- [Verified] `TaiNgheVN.Web/Services/VietnameseText.cs` L22-23 `Tokens` trả `.Distinct()` và `HashSet` khử trùng → `t, t, t` không tạo trọng số; L41 `df` đếm `d.Tokens.Distinct()`.
- [Verified] L47-50: `foreach (var t in queryTokens) if (d.Tokens.Contains(t)) score += Math.Log(...)` — mỗi token khớp chỉ cộng 1 lần, không nhân trọng số field, không nhân term frequency.

## Expected vs Actual
- Expected: token ở `Name` đóng góp gấp 3, `Brand` gấp 2 (hoặc dùng field-weight rõ ràng), TF-IDF có phản ánh mức ưu tiên trường như comment/thiết kế.
- Actual: mọi field ngang trọng số 1; `Name` không được boost; token trùng trong description/specs cũng chỉ tính 1; `t,t,t` thừa (chết) trong code.

## Failure scenario & impact
1. Query "chong on" (mở rộng `anc`, `chong on`, `noise cancelling`): sản phẩm có chữ "ANC" trong `TechSpecsJson` nhưng tên không liên quan được điểm ngang sản phẩm có tên/brand khớp mạnh hơn.
2. Nhiều sản phẩm cùng chứa "Tai nghe" trong description/specs → mọi sản phẩm có token chung đều score tương đương, thứ hạng gợi ý bị nhiễu; sản phẩm đúng tên không nổi lên.
3. Hệ quả phụ: `Take(limit)` lấy sai tập khi hòa điểm (thứ tự danh sách DB quyết định).

## Drift dimension
Business logic consistency (ranking contract vs implementation).

## Recommended fix
- Thay `HashSet<string>` bằng cấu trúc field-weighted: tính điểm theo từng trường (ví dụ `score += w_field * idf(t)` với `w_name=3, w_brand=2, w_desc=1, w_specs=1;` khớp mỗi trường hoặc đếm tần suất có clamp).
- Nếu giữ TF: dùng `Dictionary<string,int>` đếm term frequency và boost; bỏ hẳn `SelectMany(t => new[] { t, t, t })` gây hiểu nhầm.
- Thêm test ranking: sản phẩm khớp tên phải xếp trên sản phẩm chỉ khớp description/specs cùng query.

## Verification steps
1. Viết unit test với 3 product: A khớp Name, B khớp Brand, C chỉ khớp Description; query token chung → assert thứ tự A > B > C.
2. Test query có synonym (`chong on` → `anc`) vẫn hoạt động sau refactor.
3. Kiểm tra kết quả `/api/suggest?q=...` không đổi ngoài dự kiến.

## Links
- Source rules: [[BR-CATALOG-04_semantic-suggest-live-search]]
- [[00-Audit-Dashboard]]
