# TaiNgheVN — E2E Test Plan

**Mục tiêu:** chạy hết use case thật của website theo từng vai trò, phát hiện lỗi đến đâu sửa đến đó, regression toàn bộ trước khi kết luận.

**Môi trường:** local `http://localhost:5037`, ASP.NET Core 8 MVC + SQLite dev DB.

**Tài khoản test:**

| Vai trò | Tài khoản | Ghi chú |
|---|---|---|
| Khách vãng lai | — | Không đăng nhập |
| Khách hàng | `khach@tainghe.vn` / `User@123` | Seed sẵn |
| Admin | `admin@tainghe.vn` / `Admin@123` | 2FA tạm tắt trong thời gian E2E, khôi phục sau |
| Manager | `qa-manager@tainghe.vn` / `Manager@123` | Tạo qua Admin/Users/Create trong test |
| Khách hàng 2 | `qa-customer2@tainghe.vn` / `User@123` | Tạo qua Register để test IDOR |

**Quy tắc:**

- Chỉ dùng DB dev canonical `TaiNgheVN.Web/TaiNgheVN.db` (không dùng bản `TaiNgheVN.db` ở repo root); backup trước khi test.
- Không xóa dữ liệu thật/seed; chỉ tạo entity test và dọn sau.
- Mỗi FAIL phải có evidence: URL, response status/body, console log, screenshot.
- Sửa bug trong scope; shared file (Program.cs, layout, CSS/JS dùng chung) báo coordinator.
- Regression lại case vừa sửa + case liên quan trước khi chuyển case.

---

## 1. Ma trận Vai trò × Chức năng

| Chức năng | Guest | Customer | Manager | Admin |
|---|---|---|---|---|
| Home / static pages | ✅ | ✅ | ✅ | ✅ |
| Products list/filter/search/suggest | ✅ | ✅ | ✅ | ✅ |
| Product detail / quick view / variants | ✅ | ✅ | ✅ | ✅ |
| Cart (session) | ✅ | ✅ | ✅ | ✅ |
| Cart (DB) / coupon | — | ✅ | ✅ | ✅ |
| Checkout / place order / payment simulator | — | ✅ | ✅ | ✅ |
| My orders / order detail / cancel / reorder | — | ✅ | ✅ | ✅ |
| Returns | — | ✅ | ✅ | ✅ |
| Wishlist | — | ✅ | ✅ | ✅ |
| Compare | ✅ | ✅ | ✅ | ✅ |
| Review product | — | ✅ (đã mua) | ✅ | ✅ |
| Profile / addresses / 2FA | — | ✅ | ✅ | ✅ |
| Admin dashboard | — | — | ✅ | ✅ |
| Admin orders / status / invoice / export | — | — | ✅ | ✅ |
| Admin products/categories/coupons/reviews | — | — | ✅ | ✅ |
| Admin banners | — | — | — | ✅ |
| Admin users / roles / lock | — | — | — | ✅ |
| Admin inventory / PO / adjust | — | — | ✅ (view) | ✅ (full) |
| Admin reports / export | — | — | ✅ (view) | ✅ (full) |
| Admin audit logs | — | — | — | ✅ |
| Admin subscribers / chat | — | — | ✅ | ✅ |
| SignalR notifications | — | — | ✅ | ✅ |
| Public API `/api/products`, `/api/suggest` | ✅ | ✅ | ✅ | ✅ |
| JWT API `/api/auth/token`, `/api/orders` | ✅ | ✅ | ✅ | ✅ |

---

## 2. Test cases

### 2.1 Guest — Agent A

| ID | Case | Kỳ vọng |
|---|---|---|
| G01 | `/` redirect/route to Products | 200, trang sản phẩm |
| G02 | `/Home` render | 200, hero, categories, sale, footer |
| G03 | `/Products` render 57 sản phẩm | 200, grid + filter |
| G04 | Filter category/brand/price/sort | URL + kết quả đúng |
| G05 | Search keyword + `/Products/SearchSuggest` | JSON đúng, dropdown hoạt động |
| G06 | `/api/suggest?q=sony` | 200 JSON |
| G07 | `/Products/Details/1` | 200, gallery, variant, spec, review |
| G08 | Quick view | modal load partial, không lỗi |
| G09 | Compare add/remove/clear | cookie + bảng compare |
| G10 | Cart session add/update/remove | badge + tổng tiền đúng |
| G11 | `/Account/Login` / `Register` render | 200, validation hoạt động |
| G12 | Register tài khoản mới | tự login, role Customer |
| G13 | Login sai 5 lần | lockout message |
| G14 | Static pages About/Faq/Privacy/Shipping/Return | 200, nội dung đúng |
| G15 | 404 page / `/sitemap.xml` | 404 thân thiện / XML 200 |

### 2.2 Customer — Agent B

| ID | Case | Kỳ vọng |
|---|---|---|
| C01 | Login đúng | redirect, nav hiện tên |
| C02 | Profile update | lưu name/phone/address, reload giữ |
| C03 | Address CRUD + SetDefault | tạo/sửa/xóa, default đúng |
| C04 | Add to cart variant | 200, variant/price đúng |
| C05 | Update quantity / remove | tổng tiền đúng, stock check |
| C06 | Apply coupon hợp lệ / sai / hết hạn | thông báo đúng |
| C07 | Checkout COD | tạo order, trừ stock, success |
| C08 | Checkout BankTransfer | redirect PaymentSimulator, callback success |
| C09 | MyOrders list | đơn mới xuất hiện |
| C10 | OrderDetails đúng chủ | 200 |
| C11 | Cancel Pending | status Cancelled, hoàn stock/points |
| C12 | Reorder | item vào giỏ |
| C13 | Return Delivered trong 7 ngày | tạo ReturnRequest Pending |
| C14 | Return ngoài 7 ngày / lý do <10 ký tự | bị chặn |
| C15 | Wishlist toggle/remove/move all | DB + UI đúng |
| C16 | Review khi đã mua | tạo review Pending |
| C17 | Review khi chưa mua / trùng | bị chặn |
| C18 | Compare persistence | cookie giữ sau reload |
| C19 | 2FA setup/disable/recovery | flow đúng |
| C20 | Logout | session cart/DB cart xử lý đúng |
| C21 | Mobile cart/checkout | không tràn, chat không che total |
| C22 | Empty cart checkout | redirect Cart |
| C23 | Quantity 0 / âm / vượt stock | bị chặn |
| C24 | Coupon min order | bị chặn đúng |
| C25 | Order IDOR (xem đơn người khác) | 404/403 |

### 2.3 Admin / Manager — Agent C

| ID | Case | Kỳ vọng |
|---|---|---|
| A01 | Admin login (2FA tạm tắt) | vào Dashboard |
| A02 | Dashboard stats/chart/lists | render, không console error |
| A03 | Orders list/filter/search/pagination | đúng |
| A04 | Order detail + status transition hợp lệ | status đổi, log ghi |
| A05 | Status transition sai | bị chặn |
| A06 | Cancel order | hoàn stock/points/coupon |
| A07 | Print invoice | A4, đúng dữ liệu |
| A08 | Export orders CSV | file đúng |
| A09 | Product Create | tạo + upload ảnh + variant + specs |
| A10 | Product Edit | cập nhật, concurrency stamp |
| A11 | Product Delete | chặn nếu có order |
| A12 | Category CRUD | tạo/sửa/xóa, chặn nếu có product |
| A13 | Banner CRUD + toggle | upload + active |
| A14 | Coupon CRUD + toggle + export | validate %/unique |
| A15 | Review approve/delete | hiển thị storefront đúng |
| A16 | Users list/search/pagination | đúng |
| A17 | Users create + role | tạo Manager test |
| A18 | Users lock/unlock | login bị chặn/mở |
| A19 | Users delete + guard last admin | bị chặn |
| A20 | Inventory log/filter/pagination | đúng |
| A21 | Purchase Order create/complete/cancel | stock + log |
| A22 | Inventory adjust | stock + log + audit |
| A23 | Reports date range + summary | đúng |
| A24 | Reports export Excel/PDF (Admin) | file tải |
| A25 | Audit logs filter/paging/diff | đúng |
| A26 | Subscribers toggle/delete/export | đúng |
| A27 | Admin chat send/receive/mark read | SignalR/polling |
| A28 | Notification bell + mark read | badge giảm |
| A29 | Admin mobile sidebar | mở/đóng được |
| A30 | Manager access Admin-only areas | 302/403 |
| A31 | Manager orders/products/reviews | được phép |
| A32 | Manager reports view, export bị chặn | đúng |
| A33 | Manager inventory view, adjust/PO complete bị chặn | đúng |
| A34 | Manager returns approve/reject, complete bị chặn | đúng |
| A35 | Admin theme toggle | light/dark đúng |

### 2.4 Security / Authorization — Agent D

| ID | Case | Kỳ vọng |
|---|---|---|
| S01 | Guest `/Admin` | 302 login |
| S02 | Customer `/Admin` | 302/403 |
| S03 | Customer gọi Admin POST | 302/403 |
| S04 | Customer xem order người khác | 404/403 |
| S05 | Customer sửa address người khác | 404/403 |
| S06 | Customer hủy/reorder order người khác | 404/403 |
| S07 | Antiforgery thiếu/sai trên POST | 400 |
| S08 | JWT `/api/orders` không token | 401 |
| S09 | JWT token customer xem order người khác | 404/403 |
| S10 | API auth token sai | 401 |
| S11 | Input validation: giá âm, stock âm, rating ngoài 1–5 | bị chặn |
| S12 | File upload sai loại/quá 5MB | bị chặn |
| S13 | XSS trong review/chat/tên sản phẩm | được encode |
| S14 | Coupon trùng/expired/max usage | bị chặn |
| S15 | Session hết hạn | redirect login, không 500 |

### 2.5 Cross-cutting / Regression — Coordinator

| ID | Case | Kỳ vọng |
|---|---|---|
| R01 | `dotnet build` | 0 error |
| R02 | `dotnet test` | all pass |
| R03 | Smoke 23 route | all pass |
| R04 | Console/network key pages | 0 error/404 |
| R05 | Responsive 390/1440 | không tràn ngang |
| R06 | Dark mode storefront/admin | đúng token |
| R07 | Add-to-cart variant conflict | 200, không 500 |
| R08 | AVIF asset | 200 |
| R09 | Wishlist toggle | active state đúng |
| R10 | Admin 2FA restored | `TwoFactorEnabled=1` |
| R11 | Friendly 404 | 404 + HTML “Không tìm thấy trang” |
| R12 | `/Products?page=99` | clamp về trang cuối, không empty grid |
| R13 | Upload sai loại/quá 5MB | 200 validation error, không 500/stack trace |
| R14 | Security headers | nosniff, X-Frame-Options, Referrer-Policy, CSP |
| R15 | Webhook sai secret | 401, không lộ order status |

---

## 3. Phân công sub-agent

| Agent | Scope | Quyền sửa |
|---|---|---|
| **A — Guest & Auth** | G01–G15 | `AccountController`, `HomeController`, auth views, register/login |
| **B — Customer Commerce** | C01–C25 | `CartController`, `CheckoutController`, `OrdersController`, `ReturnsController`, `AddressesController`, `WishlistController`, `ProductsController` (review), commerce views |
| **C — Admin/Manager** | A01–A35 | Admin controllers/views, product CRUD, inventory, reports, audit, chat, notifications |
| **D — Security** | S01–S15 | Test-only; báo coordinator nếu cần sửa shared auth/API |
| **Coordinator** | R01–R10 + cross-cutting | `Program.cs`, layouts, shared CSS/JS, final fixes/report |

**Nguyên tắc tránh conflict:** mỗi agent chỉ sửa file trong scope; nếu cần file shared, ghi rõ và dừng case đó, coordinator xử lý.

---

## 4. Evidence format

Mỗi case ghi:

```text
ID | PASS/FAIL | URL/action | HTTP status | ghi chú | screenshot/log
```

Bug đã sửa ghi:

```text
Bug | Root cause | File | Fix | Re-test
```
