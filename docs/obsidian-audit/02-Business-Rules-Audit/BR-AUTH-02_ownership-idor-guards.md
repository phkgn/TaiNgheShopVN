---
id: BR-AUTH-02
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/OrdersController.cs
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Web/Controllers/ReturnsController.cs
  - TaiNgheVN.Web/Controllers/WishlistController.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs
  - TaiNgheVN.Web/Controllers/ChatController.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
tags:
  - audit/auth
  - audit/auth/idor
---

# BR-AUTH-02 — Resource ownership (chống IDOR) trên mọi tài nguyên per-user

## Rule statement
Mỗi tài nguyên thuộc người dùng (đơn hàng, địa chỉ, yêu cầu đổi trả, wishlist, giỏ/thanh toán, chat room,
payment status/pay lại, API orders) phải được truy vấn kèm điều kiện `UserId == currentUserId` ở tầng BE,
không phụ thuộc ID ẩn hay nút UI; mọi truy cập chéo phải trả 404/403 không lộ dữ liệu.

## Source of truth
Identity lấy từ cookie (`UserManager.GetUserAsync` / `ClaimTypes.NameIdentifier`) hoặc JWT `sub`;
không nhận `userId` từ form/query cho các truy vấn ghi.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Account/OrderDetails.cshtml:238-252` chỉ hiện Hủy khi `Pending`, hiện nút tạo return khi Delivered | [Verified] server vẫn kiểm tra lại (`AccountController.cs:477-479`, `ReturnsController.cs:127-136`) |
| FE | Không truyền `userId` từ client tới handler nhạy cảm; form chỉ gửi `id` tài nguyên | [Verified] ổn |
| API | `OrdersApiController.cs:28-35` (`Where(o => o.UserId == uid)`), `:51-54` (`o.UserId != UserId()` → 404) | [Verified] ổn |
| BE | Orders: `AccountController.cs:462,477-479,539,351,436`; Addresses: `AddressesController.cs:27,67,76,101,114` (Create ép `UserId = user.Id`, bỏ `UserId` khỏi ModelState :38-46); Returns: `ReturnsController.cs:49-51,64-66`; Wishlist: `WishlistController.cs:26-27,46-47,81,94-95`; Checkout: `CheckoutController.cs:696-697,740-744,956-959,979-981,1195-1197,1237-1241`; PaymentSimulator: `PaymentSimulatorController.cs:29-32`; Chat history: `ChatController.cs:28-30`; ChatHub: `ChatHub.cs:50-53` (SendMessage), `:87-88` (JoinRoom), `:107` (MarkRead) | [Verified] ổn |
| DB | Truy vấn EF lọc `UserId` trong SQL WHERE; không có endpoint trả toàn bộ danh sách user cho customer | [Verified] ổn |

## Consistency verdict
**Tốt trong phạm vi ownership.** Không tìm thấy IDOR đã xác minh nào trên các controller/hub thuộc AUTH.
`Admin/ChatController.cs:37,47` chỉ cho Admin/Manager đọc room bất kỳ (đúng thiết kế staff).

## Gaps / edge cases
- [Verified] `AddressesController.cs:67,76,101,114` dùng `user!.Id` sau `GetUserAsync(User)` không null-check; nếu user bị
  xoá trong lúc cookie còn hiệu lực → `NullReferenceException` (500). Không phải bypass, mức thấp.
- [Verified] `ReturnsController.Create` đọc `prior` rồi insert không transaction/unique constraint trên `OrderId` — hai
  request đồng thời có thể vượt số lượng đã mua; thuộc phạm vi RMA, ghi nhận chéo.
- [Unverified/Assumed] `PaymentStatus`/`Success` trả 403/404 khác nhau cho đơn người khác — không lộ tồn tại đơn
  (cả hai đều không trả dữ liệu), nhưng khác status code (403 vs 404) giữa các action.

## Linked issues
- Không có issue AUTH mới (ownership nhất quán). Liên quan hiển thị: [[BR-AUTH-01_role-authorization-stealth-admin]].

## Evidence
- `AccountController.cs:455-465`, `CheckoutController.cs:973-989`, `CheckoutController.cs:1188-1231`, `ChatHub.cs:43-113`, `OrdersApiController.cs:23-68`, `AddressesController.cs:33-125`.
