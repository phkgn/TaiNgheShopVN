---
id: ISSUE-DB-002
type: issue
severity: High
status: open
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Core/Entities/Product.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
tags:
  - audit/db
  - db/stock
  - db/integrity
---

# ISSUE-DB-002 — `Product.Stock` và tổng `ProductVariant.Stock` là hai nguồn sự thật và đã drift thực tế

## Summary
Tồn kho được lưu song song ở `Products.Stock` và `ProductVariants.Stock`, đồng bộ bằng code ở nhiều nhánh khác nhau. Seed đã lệch ngay từ model; DB thực có 4 sản phẩm lệch; các màn hình/validator khác nhau đọc nguồn khác nhau.

## Severity rationale
High: bán theo variant kiểm `variant.Stock`, hiển thị/low-stock/filter có chỗ đọc `Product.Stock`; lệch tồn kho dẫn tới hiển thị sai, cảnh báo sai, oversell hoặc khóa bán sai.

## Evidence
- `AppDbContext.cs:345` Product 1 `Stock = 25`; `:407-408` variants 1/2 `Stock = 25` + `10` = 35 → seed lệch 10 — [Verified].
- Sync rải rác: `StockService.cs:84, 118, 147, 181, 205, 239`; `ProductsController.cs:442-445`; `ProductsController.cs:349` (set trực tiếp từ form) — [Verified].
- Live `TaiNgheVN.Web/TaiNgheVN.db`: Products 4/5/8/10 lệch `Product.Stock - sum(variant.Stock)` = −1, −1, +21, +10 — [Verified].
- Đọc khác nguồn: Checkout variant check `variant.Stock` (`CheckoutController.cs:479-487`; `StockService.cs:65-70`), non-variant check `Product.Stock` (`CheckoutController.cs:489-493`); low-stock dùng `p.Stock` (`StockService.cs:22-25`); `ProductsController` filter `p.Stock` (`ProductsController.cs:43-44`); hiển thị variant dùng `TotalVariantStock` (`Views/Products/Edit.cshtml:58-62`) — [Verified].
- Không có DB CHECK/trigger; SQLite `Products.Stock` INTEGER không ràng buộc — [Verified].

## Expected vs Actual
- Expected: một nguồn chuẩn theo loại sản phẩm; `Product.Stock` luôn = tổng variant với SP có variant; không âm.
- Actual: seed lệch; live lệch ±; không có cơ chế reconcile hay constraint.

## Failure scenario & impact
- Product 8 (`Sony WH-1000XM6`): `Product.Stock=43` nhưng tổng variant=22. Filter low-stock/out-stock dùng `Product.Stock` báo còn 43; khách chọn variant thấy hết hàng/không đủ; báo cáo inventory (`ReportsController.cs:37-43`) tính theo variant còn 22. Ngược lại Products 4/5 tổng variant > Product.Stock −1: điều chỉnh variant/aggregate có thể ghi đè hoặc báo thiếu 1.
- Admin sửa Product có variant và gửi `Stock` (readonly trên UI nhưng vẫn bind) → `ProductsController.cs:349` gán `existing.Stock = product.Stock`, sau đó `:442-445` ghi đè bằng tổng posted variants; nếu form thiếu variant bị disable/không post, tổng có thể sai.

## Drift dimension
Business logic consistency + Architecture/SSOT/state sync.

## Recommended fix
- Bỏ cột lưu trùng hoặc coi `Product.Stock` là computed (không map cột) cho SP có variant; nếu giữ, mọi write phải đi qua một helper duy nhất trong transaction và thêm ràng buộc/trigger hoặc background reconcile.
- Sửa seed Product 1 (`Stock = 35` hoặc bỏ cột), thêm migration/backfill `Products.Stock = (SELECT SUM(Stock) FROM ProductVariants WHERE ProductId=Products.Id)` cho SP có variant.
- Thống nhất mọi check/display/filter dùng cùng hàm lấy tồn kho khả dụng.

## Verification steps
1. Query live: `SELECT p.Id,p.Stock,SUM(v.Stock) FROM Products p JOIN ProductVariants v ON v.ProductId=p.Id GROUP BY p.Id HAVING p.Stock<>SUM(v.Stock)` → 0 dòng.
2. Test tạo SP có 2 variant, bán 1 variant, hủy đơn, hoàn RMA, Adjust từng variant, Edit product → `Product.Stock` luôn = sum.
3. Chạy filter low/out và low-stock alert trên SP variant → khớp tổng variant.

## Links
- Source rule: [[BR-DB-02_stock-integrity-and-concurrency]]
- Liên quan: [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]]
