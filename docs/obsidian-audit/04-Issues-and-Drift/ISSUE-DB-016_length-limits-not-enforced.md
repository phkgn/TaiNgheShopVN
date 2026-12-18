---
id: ISSUE-DB-016
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 13832e2
source_files:
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Views/Returns/Create.cshtml
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
tags:
  - audit/db
  - db/validation
  - db/length
---

# ISSUE-DB-016 — Giới hạn độ dài chỉ nằm ở metadata EF/SQLite không cưỡng chế; nhiều write path không validate max length

## Summary
`HasMaxLength`/`[StringLength]` trên entity không được SQLite cưỡng chế (TEXT không giới hạn). Một số write path không kiểm tra max độ dài: `ReturnRequest.Reason` (>500), `Review.Comment` (>1000), `ChatMessage.RoomId/SenderName` (>100). Dữ liệu vượt chuẩn bị lưu âm thầm, gây lỗi khi đọc/ghi provider khác hoặc vi phạm contract hiển thị.

## Severity rationale
Low: hiện dữ liệu live còn ngắn, không crash SQLite; rủi ro dữ liệu bẩn, lỗi khi đổi provider hoặc UI vỡ; dễ sửa bằng validation server.

## Evidence
- `AppDbContext.cs:310` `ReturnRequest.Reason` `IsRequired().HasMaxLength(500)`; `:168` `Review.Comment` `HasMaxLength(1000)`; `:322-324` `ChatMessage.RoomId` 100, `SenderName` 100, `Message` 2000 — [Verified].
- `Controllers/ReturnsController.cs:71-75`: chỉ check `string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 10`; không check >500 — [Verified].
- `Views/Returns/Create.cshtml`: `<textarea name="reason" ... minlength="10" required>` không `maxlength` — [Verified].
- `ProductsController.cs:134-166` `AddReview`: validate rating 1–5 (`:149-153`) và duplicate/purchased, nhưng `comment` không check length trước khi tạo `Review` (`:155-165`) — [Verified].
- `ChatHub.cs:49-70` `SendMessage`: check `message.Length > 2000` nhưng không check `roomId.Length`/`senderName`; `RoomId` lấy từ tham số client (staff có thể gửi room dài) — [Verified].
- Live DB hiện tại: `MAX(length(Reason))` ReturnRequests = 45, `MAX(length(Comment))` Reviews = 62, Chat message = 75 → chưa có dữ liệu vượt — [Verified].
- `Program.cs:26-30` chặn provider khác SQLite, nên rủi ro chuyển provider là tương lai [Unverified/Assumed].

## Expected vs Actual
- Expected: mọi field có max length trong model/snapshot được validate tại controller/hub (ModelState hoặc check tường minh) trả lỗi 400/validation message.
- Actual: chuỗi dài hơn max được lưu vào SQLite; `Product.TechSpecsJson`/`ReturnRequest.Reason` không giới hạn hiệu lực.

## Failure scenario & impact
Khách gửi ReturnRequest với reason 10.000 ký tự (hoặc script gửi) → lưu thành công vì SQLite không chặn; Admin/Returns/Details hiển thị vỡ layout; báo cáo/CSV phình; nếu sau này chuyển SQL Server/Postgres, `INSERT` có thể fail hoặc cần truncate migration. Review comment tương tự.

## Drift dimension
Cross-layer contract/validation drift (UI/Model metadata vs BE vs SQLite).

## Recommended fix
- Thêm validation server: `reason.Trim().Length > 500` → lỗi; review `comment?.Trim().Length > 1000` → lỗi; `ChatHub` check `roomId.Length <= 100` và cắt/validate senderName.
- Thêm `maxlength` ở textarea/UI để đồng bộ FE.
- Có thể thêm CHECK constraint `length(Reason) <= 500` trong migration SQLite nếu muốn DB cưỡng chế (đổi schema cần cân nhắc).

## Verification steps
1. POST Return Create với reason 501 ký tự → bị chặn, không tạo ReturnRequest.
2. POST AddReview comment 1001 ký tự → bị chặn (hiện tạo thành công).
3. Gọi hub SendMessage với roomId 101 ký tự → bị từ chối/không lưu.

## Links
- Source rule: [[BR-DB-10_app-vs-db-constraint-enforcement]]
- Liên quan: [[BR-DB-05_money-enum-json-persistence]]

## Fix Verification
- **Status:** fixed (batch wave 19) · **fix_commit:** `13832e2` (rework; prior `53959a6`; merge `dbe58f9` gộp STOCK-011/DB-018) · **red_commit:** `a282e17` + rework `a2cb7bd` · **baseline:** `d90aaf5` (branch `fix/db-016-lengths`) · **integrator HEAD:** `5cedb7b`.
- **Root cause:** `HasMaxLength`/`[StringLength]` trên entity/EF không được enforce bởi SQLite (TEXT unlimited) và controller/hub/service không validate/truncate đồng bộ → input quá dài (review comment, chat message/room/sender, product name/brand/desc/TechSpecs, banner/category/coupon/address/orderlog/point/stocklog/auditlog/PO) lọt vào DB hoặc lỗi provider, drift app-vs-DB.
- **Fix tóm tắt:** thêm `TextLimit` (Core/Utils, surrogate-safe truncate) + shared max-length constants + `[StringLength]` annotations trên các entity (Review.Comment 1000, ChatMessage room/sender/message, Product name/brand/image/app caps specs 4000/desc 20000, Banner/Category/Coupon/OrderLog/PointTransaction/StockLog/PurchaseOrder/AuditLog/UserAddress); `AppDbContext` dùng constants (không đổi model/migration); validate/truncate tường minh tại `ProductsController` AddReview/Create/Edit, `AddressesController` Create/Edit/Delete + `[HttpPost, ValidateAntiForgeryToken]` trên public actions, `BannersController`, `CategoriesController`, `CouponsController`, `InventoryController` CreatePO/Adjust, Admin `OrdersController`/`ChatController`, `ChatHub`/`ChatMessaging`, `AuditLogger`, `StockService`, `MembershipPointsService`; Razor views thêm `maxlength` + `TextLimit`; giữ RMA-009/MSG-011 + merge behavior STOCK-011/DB-018.
- **Files changed (40+):** `TaiNgheVN.Core/Utils/TextLimit.cs` (mới), entity constants (Review, ChatMessage, Product, PurchaseOrder, StockLog, OrderLog, AuditLog, PointTransaction, Category, Banner, Coupon, UserAddress), `AppDbContext.cs`, controllers/hub/services/list (`ProductsController`, `InventoryController`, `CategoriesController`, `BannersController`, `CouponsController`, `ChatController` Admin, `OrdersController` Admin, `ReturnsController` Admin, `AddressesController`, `ChatHub`, `ChatMessaging`, `AuditLogger`, `StockService`, `MembershipPointsService`), views (Products Details/Create/Edit/_TechSpecsEditor, _ChatWidget, Admin Chat/Index, Inventory Index/CreatePO, Categories Create/Edit, Banners Create/Edit, Coupons Create, Addresses Create/Edit), `TaiNgheVN.Tests/AuditFix_ISSUE_DB-016_Tests.cs` (mới).
- **Reject → rework (đã đóng):** prover-med-a REJECT seq 823/824: `AddressesController.Delete` bị mất `[HttpPost, ValidateAntiForgeryToken]` (attrs rơi sang private helper), merge conflict với STOCK-011, thiếu Address views/tests boundary. Rework red `a2cb7bd` / merge `dbe58f9` + fix `13832e2`: attrs đặt trực tiếp trên public `Delete` + reflection test, giữ cả 2 behavior merge, thêm maxlength/overlong/boundary tests Address, document Product Description/TechSpecs app-level caps. Prover-med-a final PASS seq 831; critic-7 PASS seq 835.
- **Commands + raw result:**
  - Red `a282e17`; rework red `a2cb7bd` (chỉ thêm 221 dòng test, không weaken); targeted `AuditFix_ISSUE_DB_016` (worktree) → Total 48, Passed 48, Failed 0, Skipped 0; combined DB-016+STOCK-011+DB-018 → 69/69 pass; related 338/338; branch full `dotnet test TaiNgheVN.sln` → Passed 1216, Failed 0, Skipped 0, Total 1216.
  - Integrator batch wave 19 (seq 837, HEAD `5cedb7b`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1223, Failed: 0, Skipped: 0, Total: 1223` (+103); 23 migrations coherent; `has-pending-model-changes` EXIT 0; fresh DB migrate 23/23 2 lần ổn định; Web DB 11 applied + 12 pending deploy migrations.
- **Gate confirmations:** prover-med-a PASS recheck (seq 831; sau reject seq 823/824 → rework `13832e2`) · critic-7 PASS (seq 835) · integrator-4 batch wave 19 PASS (seq 837) · coordinator duyệt (seq 838).
- **Alias resolved:** [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]] (nâng partial → fixed; prior `1ac2c23`), [[ISSUE-STOCK-007_addreview-comment-length-unbounded]] (cùng fix `13832e2`).
- **Residual (non-blocking):** vẫn không có DB CHECK constraint (SQLite không enforce length; enforce ở app/annotation); Product Description/TechSpecs giới hạn app-level (specs 4000/desc 20000) không DB constraint; `TextLimit` truncate thay vì reject ở một số field (xem validation từng controller); `AddressesController` attrs đã khôi phục + reflection test; merge với STOCK-011/DB-018 giữ cả hai; shared 40-file scope rộng (mọi entity liên quan được rà); preview/HTML editor TechSpecs có thể cắt chuỗi dài; test controller/annotation, không browser.
