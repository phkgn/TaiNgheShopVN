# 🎧 TaiNgheVN — Frontend Design Summary

> Tài liệu tóm tắt toàn bộ thiết kế giao diện người dùng (Frontend) của website thương mại điện tử TaiNgheVN.

---

## 📋 Mục lục

1. [Tổng quan kiến trúc](#1-tổng-quan-kiến-trúc)
2. [Hệ thống màu sắc](#2-hệ-thống-màu-sắc)
3. [Typography](#3-typography)
4. [Layout & Grid](#4-layout--grid)
5. [Thanh điều hướng (Navbar)](#5-thanh-điều-hướng-navbar)
6. [Hero & Banner Carousel](#6-hero--banner-carousel)
7. [Product Card](#7-product-card)
8. [Trang chi tiết sản phẩm](#8-trang-chi-tiết-sản-phẩm)
9. [Giỏ hàng & Checkout](#9-giỏ-hàng--checkout)
10. [So sánh sản phẩm](#10-so-sánh-sản-phẩm)
11. [Danh sách yêu thích (Wishlist)](#11-danh-sách-yêu-thích-wishlist)
12. [Hệ thống tài khoản & Membership](#12-hệ-thống-tài-khoản--membership)
13. [Admin Dashboard](#13-admin-dashboard)
14. [Dark Mode](#14-dark-mode)
15. [Responsive Design](#15-responsive-design)
16. [Animation & Transition](#16-animation--transition)
17. [Hệ thống thông báo](#17-hệ-thống-thông-báo)
18. [Thư viện & Công nghệ](#18-thư-viện--công-nghệ)
19. [Danh sách Views](#19-danh-sách-views)
20. [Icon System](#20-icon-system)

---

## 1. Tổng quan kiến trúc

| Thành phần         | Công nghệ                                    |
| ------------------- | --------------------------------------------- |
| **View Engine**     | ASP.NET Core Razor (`.cshtml`)                |
| **CSS Framework**   | Bootstrap 5 + ~1.900 dòng CSS tùy chỉnh      |
| **Icon**            | Bootstrap Icons 1.11.3 (CDN)                  |
| **JavaScript**      | Vanilla JS + jQuery                           |
| **Charts**          | Chart.js 4.4.7 (Admin)                        |
| **Real-time**       | SignalR 8.0.7 (Admin notifications)           |
| **Language**        | Vietnamese (`<html lang="vi">`)               |

### Cấu trúc thư mục Views

```
Views/
├── Shared/
│   ├── _Layout.cshtml              ← Layout chính (storefront)
│   ├── _ValidationScriptsPartial   ← jQuery Validate
│   ├── Error.cshtml
│   └── Components/Cart/Default     ← ViewComponent giỏ hàng (badge)
├── Home/         (6 views)         ← Trang chủ, About, FAQ, Policies
├── Products/     (5 views)         ← Danh sách, Chi tiết, CRUD
├── Cart/         (1 view)          ← Giỏ hàng
├── Checkout/     (3 views)         ← Thanh toán, Xác nhận, Thành công
├── Orders/       (2 views)         ← Lịch sử đơn hàng
├── Account/      (6 views)         ← Login, Register, Profile, MyOrders
├── Compare/      (1 view)          ← So sánh sản phẩm
├── Wishlist/     (1 view)          ← Danh sách yêu thích
└── PaymentSimulator/ (1 view)      ← Giả lập cổng thanh toán

Areas/Admin/Views/
├── Shared/_AdminLayout.cshtml      ← Layout Admin
├── Dashboard/    (1 view)          ← Bảng điều khiển
├── Orders/       (3 views)         ← Quản lý đơn hàng, In hóa đơn
├── Users/        (2 views)         ← Quản lý người dùng
├── Categories/   (3 views)         ← CRUD Danh mục
├── Banners/      (3 views)         ← CRUD Banner
└── Reviews/      (1 view)          ← Kiểm duyệt đánh giá
```

---

## 2. Hệ thống màu sắc

### CSS Custom Properties (`:root`)

```css
/* ── Màu chính ── */
--primary:        #6366F1;    /* Indigo — màu thương hiệu */
--primary-dark:   #4F46E5;
--primary-darker: #4338CA;
--accent:         #EC4899;    /* Pink — điểm nhấn */

/* ── Nền & Bề mặt ── */
--bg:             #F1F5F9;    /* Slate-100 */
--surface:        #FFFFFF;

/* ── Văn bản ── */
--text:           #0F172A;    /* Slate-900 */
--text-secondary: #475569;    /* Slate-600 */
--text-muted:     #94A3B8;    /* Slate-400 */

/* ── Viền ── */
--border:         #E2E8F0;    /* Slate-200 */

/* ── Trạng thái ── */
--success:        #10B981;    /* Emerald */
--warning:        #F59E0B;    /* Amber */
--danger:         #EF4444;    /* Red */
--info:           #06B6D4;    /* Cyan */
```

### Shadows

```css
--shadow-sm: 0 1px 2px rgba(0,0,0,0.05);
--shadow:    0 4px 6px -1px rgba(0,0,0,0.1), 0 2px 4px -2px rgba(0,0,0,0.1);
--shadow-lg: 0 10px 15px -3px rgba(0,0,0,0.1), 0 4px 6px -4px rgba(0,0,0,0.1);
--shadow-xl: 0 20px 25px -5px rgba(0,0,0,0.1), 0 8px 10px -6px rgba(0,0,0,0.1);
```

### Border Radius

```css
--radius:    12px;
--radius-sm: 8px;
--radius-lg: 16px;
```

### Bảng màu mở rộng

| Mục đích              | Màu                                    | Hex Code                 |
| ---------------------- | --------------------------------------- | ------------------------ |
| Navbar gradient        | Deep Indigo                             | `#1E1B4B` → `#3730A3`   |
| Footer                 | Dark Navy                               | `#0F172A`                |
| Admin navbar           | Slate gradient                          | `#1E293B` → `#0F172A`   |
| Star ratings           | Amber                                   | `#F59E0B`                |
| Flash sale badge       | Red → Orange gradient                   | `#EF4444` → `#F97316`   |
| Tồn kho — Còn hàng    | Green badge                             | bg `#D1FAE5` / text `#065F46` |
| Tồn kho — Sắp hết     | Yellow badge                            | bg `#FEF3C7` / text `#92400E` |
| Tồn kho — Hết hàng    | Red badge                               | bg `#FEE2E2` / text `#991B1B` |
| Membership Gold        | Amber gradient                          | `#FBBF24` → `#D97706`   |
| Membership Silver      | Gray gradient                           | `#6B7280` → `#9CA3AF`   |
| Membership Bronze      | Brown gradient                          | `#92400E` → `#CD7F32`   |

---

## 3. Typography

```css
font-family: 'Segoe UI', -apple-system, BlinkMacSystemFont, 'Helvetica Neue', sans-serif;
font-size:   15px (mobile) → 16px (≥768px);
line-height: 1.6;
color:       var(--text);  /* #0F172A */
```

| Thành phần          | Size     | Weight | Ghi chú                       |
| -------------------- | -------- | ------ | ----------------------------- |
| Body text            | 15-16px  | 400    | Line-height 1.6               |
| Section title        | —        | 700    | Có underline accent `::after`  |
| Card title           | 1rem     | 600    | 2-line clamp                   |
| Product price        | —        | 700    | Color: `var(--primary)`        |
| Hero heading         | 2.75rem  | 800    | Responsive → 2rem mobile       |
| Table header         | 0.85rem  | 600    | Uppercase, letter-spacing 0.5px|
| Form label           | 0.9rem   | 600    | —                              |
| Badge / Small text   | 0.75-0.85rem | 500-700 | —                          |

---

## 4. Layout & Grid

### Storefront Layout (`_Layout.cshtml`)

```
┌─────────────────────────────────────────────────┐
│  NAVBAR  (gradient indigo, fixed/sticky)         │
├─────────────────────────────────────────────────┤
│                                                  │
│  MAIN CONTENT  (@RenderBody)                     │
│  └── container (max-width Bootstrap default)     │
│                                                  │
├─────────────────────────────────────────────────┤
│  FOOTER  (3 cột: About | Links | Contact)       │
│  Background: #0F172A                             │
├─────────────────────────────────────────────────┤
│  TOAST CONTAINER  (fixed bottom-right, z:9999)   │
└─────────────────────────────────────────────────┘
```

### Admin Layout (`_AdminLayout.cshtml`)

```
┌─────────────────────────────────────────────────┐
│  ADMIN NAVBAR  (slate gradient)                  │
│  ├── Brand: "Admin Panel"                        │
│  ├── Nav: Dashboard, Products, Orders, Users...  │
│  └── Right: 🔔 Notification Bell, Home, Logout   │
├─────────────────────────────────────────────────┤
│                                                  │
│  ADMIN MAIN  (bg: #F0F2F5, padding: 2rem)        │
│  └── @RenderBody                                 │
│                                                  │
├─────────────────────────────────────────────────┤
│  ADMIN FOOTER                                    │
└─────────────────────────────────────────────────┘
```

### Product Grid

```
Sử dụng Bootstrap Grid:
- Mobile:  col-sm-6    → 2 cột
- Tablet:  col-lg-3    → 4 cột (trang danh sách)
- Desktop: col-xl-4    → 3 cột (trang chi tiết related)
```

---

## 5. Thanh điều hướng (Navbar)

### Storefront Navbar

```css
.navbar-custom {
  background: linear-gradient(135deg, #1E1B4B 0%, #312E81 50%, #3730A3 100%);
  box-shadow: 0 4px 20px rgba(0, 0, 0, 0.3);
  padding: 0.5rem 0;
}
```

| Phần tử           | Thiết kế                                          |
| ------------------ | ------------------------------------------------- |
| Brand              | "🎧 TaiNgheVN" — 700 weight, 1.35rem              |
| Nav links          | White 80% opacity → 100% on hover, pill bg         |
| Cart badge         | `position: absolute`, red bg, 0.65rem, pulse anim  |
| Dark mode toggle   | `bi-moon-stars` / `bi-sun-fill`, 34px circle        |
| Register button    | Translucent white bg, border: white 30%             |
| Mobile             | Hamburger toggler with inverted (white) icon        |

### Admin Navbar

```css
.admin-navbar {
  background: linear-gradient(135deg, #1E293B, #0F172A);
  box-shadow: 0 2px 10px rgba(0, 0, 0, 0.2);
}
```

- Notification bell: `bi-bell` với badge đếm đơn mới (SignalR real-time)
- Dropdown 340px: danh sách đơn hàng mới, border-left accent xanh

---

## 6. Hero & Banner Carousel

### Hero Section

```css
.hero-section {
  background: linear-gradient(135deg, #1E1B4B 0%, #312E81 30%, #4338CA 60%, #6366F1 100%);
  padding: 5rem 0;
  position: relative;
  overflow: hidden;
}
```

- Pseudo-elements `::before` & `::after`: vòng tròn trang trí mờ (400px & 300px)
- CTA: `btn-light btn-lg` với shadow

### Banner Carousel

```
┌──────────────────────────────────────────┐
│  ┌─ slide ─────────────────────────────┐ │
│  │  background-image: url(...)         │ │
│  │  ┌─ overlay ─────────────────────┐  │ │
│  │  │  gradient: black → transparent │  │ │
│  │  │  ┌─ content ───────────────┐  │  │ │
│  │  │  │  Title (2.5rem, 700)    │  │  │ │
│  │  │  │  Description            │  │  │ │
│  │  │  │  [CTA Button]           │  │  │ │
│  │  │  └─────────────────────────┘  │  │ │
│  │  └───────────────────────────────┘  │ │
│  └─────────────────────────────────────┘ │
│  ◄  ○ ● ○  ►   (indicators + controls)  │
└──────────────────────────────────────────┘
Min-height: 350px (mobile: 220px)
Auto-play: 5s interval
```

---

## 7. Product Card

```
┌──────────────────────────┐
│  ♥ (wishlist, top-right) │  ← 36px circle, pulse animation
│  ┌────────────────────┐  │
│  │                    │  │  ← 220px height, object-fit: cover
│  │     PRODUCT IMG    │  │     Gradient fallback: #F8FAFC → #EEF2FF
│  │                    │  │     Hover: scale(1.08) in 400ms
│  └────────────────────┘  │
│  [-20%]  [Còn hàng]      │  ← Sale badge (red) + Stock badge
│                           │
│  Tên sản phẩm (2 lines)  │  ← font-weight: 600, line-clamp: 2
│  ★★★★☆ (4.0)             │  ← Star rating, color: #F59E0B
│                           │
│  6,190,000₫               │  ← Original price (strikethrough)
│  5,490,000₫               │  ← Sale price (var(--primary), 700)
│                           │
│  [Chi tiết] [🔄] [🛒]    │  ← Action buttons
└──────────────────────────┘
```

### CSS chính

```css
.product-card {
  border: 1px solid var(--border);
  border-radius: var(--radius);
  transition: var(--transition);
  overflow: hidden;
}

.product-card:hover {
  transform: translateY(-2px);
  box-shadow: var(--shadow-lg);
}

.product-card:hover .product-img-wrapper img {
  transform: scale(1.08);
}
```

### Các trạng thái

| Trạng thái          | Visual                                    |
| -------------------- | ----------------------------------------- |
| Còn hàng             | Badge xanh lá: bg `#D1FAE5`, text `#065F46` |
| Sắp hết hàng         | Badge vàng: bg `#FEF3C7`, text `#92400E`    |
| Hết hàng             | Badge đỏ: bg `#FEE2E2`, text `#991B1B`      |
| Đang giảm giá        | Badge đỏ pill `-XX%`, vị trí top-left        |
| Trong wishlist        | Heart icon filled đỏ + pulse animation       |

---

## 8. Trang chi tiết sản phẩm

```
┌─ Breadcrumb ──────────────────────────────────────┐
│  Trang chủ > Sản phẩm > [Tên SP]                  │
└────────────────────────────────────────────────────┘

┌─ Detail Card (max-width: 900px) ──────────────────┐
│  ┌──── Col 5 ────┐  ┌──── Col 7 ──────────────┐  │
│  │                │  │ Tên sản phẩm (1.75rem)   │  │
│  │  MAIN IMAGE   │  │ ★★★★☆ 4.0 (12 đánh giá)  │  │
│  │  (500px max)  │  │                           │  │
│  │                │  │ 6,190,000₫  5,490,000₫   │  │
│  ├────────────────┤  │                           │  │
│  │ [img] [img]... │  │ Danh mục: Tai nghe        │  │
│  │ (thumbnails    │  │ Thương hiệu: Apple        │  │
│  │  70×70px)      │  │ Tình trạng: [Còn hàng]    │  │
│  └────────────────┘  │                           │  │
│                      │ Mô tả ngắn...             │  │
│                      │                           │  │
│                      │ [🛒 Thêm vào giỏ]         │  │
│                      │ [♥ Yêu thích] [🔄 So sánh] │  │
│                      └───────────────────────────┘  │
├─────────────────────────────────────────────────────┤
│  📋 Thông số kỹ thuật                               │
│  ┌─────────────────────────────────────────────┐    │
│  │ 🎵 Driver     │ 11mm Custom                  │    │
│  │ ⚡ Impedance   │ 16 Ohm                      │    │
│  │ 🔊 Frequency  │ 20Hz - 20kHz                │    │
│  │ 📶 Bluetooth  │ 5.3                          │    │
│  │ 🔋 Battery    │ 6h (30h with case)           │    │
│  │ ⚖ Weight      │ 5.3g                         │    │
│  └─────────────────────────────────────────────┘    │
├─────────────────────────────────────────────────────┤
│  ⭐ Đánh giá sản phẩm                               │
│  ┌─ Review item ───────────────────────────────┐    │
│  │ border-left: 3px solid var(--primary)       │    │
│  │ UserName  ★★★★★  |  01/01/2025              │    │
│  │ Nội dung đánh giá...                        │    │
│  └─────────────────────────────────────────────┘    │
│  ┌─ Form đánh giá (authenticated only) ────────┐   │
│  │ Chọn sao: ★★★★★ (interactive click)         │   │
│  │ Nội dung: [textarea]                         │   │
│  │ [Gửi đánh giá]                               │   │
│  └──────────────────────────────────────────────┘   │
├─────────────────────────────────────────────────────┤
│  🔗 Sản phẩm liên quan (grid col-sm-6 col-xl-4)    │
└─────────────────────────────────────────────────────┘
```

### Gallery Thumbnails

- 70×70px, border: 2px solid, opacity: 0.6 → selected: border primary, opacity 1
- Click → swap main image `src`

---

## 9. Giỏ hàng & Checkout

### Giỏ hàng (Cart)

```
┌─ Cart Table ────────────────────────────────────┐
│  [Img 56×56] | Tên SP | Đơn giá | SL | Tổng   │
│  ─────────────────────────────────────────────── │
│  [img]  AirPods Pro  5,490,000₫  [-]2[+]  ...  │
│  [img]  Sony WH-1000 8,490,000₫  [-]1[+]  [🗑] │
└─────────────────────────────────────────────────┘

┌─ Coupon Section (dashed border) ────────────────┐
│  [     MÃ GIẢM GIÁ     ] [ÁP DỤNG]            │
└─────────────────────────────────────────────────┘

┌─ Cart Summary ──────────────────────────────────┐
│  border-top: 3px solid var(--primary)           │
│  ─────────────────────────────────────────────── │
│  Tạm tính:           13,980,000₫                │
│  Giảm giá thành viên: -1,398,000₫              │
│  ─────────────────────────────────────────────── │
│  Tổng cộng:          12,582,000₫                │
│                                                  │
│  [🛒 TIẾN HÀNH THANH TOÁN]                      │
└─────────────────────────────────────────────────┘
```

### Checkout (3 bước wizard)

```
  ①───────②───────③
  Giỏ hàng  Giao hàng  Thanh toán

Step circles: 36×36px, gradient primary khi active
Connector lines: 3px, primary khi completed
```

#### Phương thức thanh toán

```css
.payment-option:has(input:checked) {
  border-color: var(--primary);
  background: #EEF2FF;
  box-shadow: 0 0 0 3px rgba(99, 102, 241, 0.15);
}
```

Các lựa chọn:
- 💵 Thanh toán khi nhận hàng (COD)
- 🏦 Chuyển khoản ngân hàng → redirect PaymentSimulator

### Payment Simulator (Giả lập cổng thanh toán)

```
┌─ Standalone page (layout: null) ───────────────┐
│  Background: linear-gradient(#0F172A, #1E293B)  │
│                                                  │
│  ┌─ Card ─────────────────────────────────────┐ │
│  │  🏦 Cổng Thanh Toán Ngân Hàng             │ │
│  │  Mã đơn: #1234                             │ │
│  │  Số tiền: 5,490,000 VND                    │ │
│  │  ┌──────────────┐                          │ │
│  │  │  FAKE QR     │  ← CSS grid pattern      │ │
│  │  │  CODE        │                          │ │
│  │  └──────────────┘                          │ │
│  │  ⏳ Tự động xác nhận sau 3 giây...         │ │
│  │  [████████░░░░]  ← progress bar animation   │ │
│  │                                             │ │
│  │  [✅ Thanh toán] [❌ Hủy bỏ]               │ │
│  └─────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────┘
Auto-redirect sau 3 giây → callback?status=Success
```

---

## 10. So sánh sản phẩm

```
┌─ Compare Table (horizontal scroll) ────────────────────┐
│  Min-width: 700px                                       │
│                                                         │
│  ┌─────────┬──────────┬──────────┬──────────┐          │
│  │ (label) │ SP 1     │ SP 2     │ [+ Thêm] │          │
│  │         │ [img]    │ [img]    │           │          │
│  │         │ Tên      │ Tên      │           │          │
│  ├─────────┼──────────┼──────────┤           │          │
│  │ Giá     │ 5.49M ✅ │ 8.49M    │           │  ← Best │
│  │ Driver  │ 11mm     │ 30mm  ⚡ │           │  ← Diff │
│  │ Pin     │ 6h       │ 30h   ✅ │           │          │
│  └─────────┴──────────┴──────────┴──────────┘          │
│                                                         │
│  Diff rows: highlighted yellow (#FFFBEB)                │
│  Best value: highlighted green (#ECFDF5)                │
└─────────────────────────────────────────────────────────┘

📱 Mobile: FAB button (56px circle, fixed bottom-right)
```

---

## 11. Danh sách yêu thích (Wishlist)

### Nút Wishlist trên Product Card

```css
.wishlist-heart-btn {
  position: absolute;
  top: 10px;
  right: 10px;
  width: 36px;
  height: 36px;
  border-radius: 50%;
  background: rgba(255, 255, 255, 0.9);
  color: #94A3B8;
}

.wishlist-heart-btn.active {
  color: #EF4444;       /* Red heart */
  background: #FEE2E2;  /* Light red bg */
  animation: heartPulse 0.4s ease;
}
```

### Trang Wishlist

- Grid layout giống trang sản phẩm
- Nút xóa khỏi wishlist + Thêm vào giỏ

---

## 12. Hệ thống tài khoản & Membership

### Form Login/Register

```
┌─ Auth Card ──────────────────────────┐
│  max-width: 500px, mx-auto           │
│  border-top: 4px solid var(--primary) │
│                                       │
│  🔒 Icon circle (64px, primary bg)   │
│  Đăng nhập / Đăng ký                 │
│                                       │
│  [Email input]                        │
│  [Password input] [👁 toggle]         │
│  [Remember me]                        │
│  [ĐĂNG NHẬP]                         │
│                                       │
│  ┌─ Demo Credentials ─────────────┐  │
│  │  Admin: admin@tainghe.vn       │  │
│  │  Khách: khach@tainghe.vn       │  │
│  │  [Điền Admin] [Điền Khách]     │  │
│  └────────────────────────────────┘  │
└───────────────────────────────────────┘
```

### Membership Card (Thẻ thành viên)

```css
/* 3 cấp độ gradient */
.membership-bronze { background: linear-gradient(135deg, #92400E, #B45309, #CD7F32); }
.membership-silver { background: linear-gradient(135deg, #6B7280, #9CA3AF, #D1D5DB); }
.membership-gold   { background: linear-gradient(135deg, #FBBF24, #F59E0B, #D97706); }
```

```
┌─ Membership Card ────────────────────┐
│  radial-gradient overlay (highlight) │
│                                       │
│  🏆 GOLD MEMBER                      │
│  Nguyễn Văn A                        │
│                                       │
│  Điểm: 10,000 pts                    │
│  [████████████████░░] 10K / 20K      │
│                                       │
│  Giảm giá: [15%]                     │
└───────────────────────────────────────┘
```

| Hạng     | Điểm       | Giảm giá | Gradient              |
| -------- | ---------- | -------- | --------------------- |
| Bronze   | 0 - 4,999  | 5%       | Brown → Copper        |
| Silver   | 5,000+     | 10%      | Gray → Light Gray     |
| Gold     | 10,000+    | 15%      | Amber → Dark Amber    |

### Order Timeline (Lịch sử đơn hàng)

```
  ●─────●─────●─────○─────○
  Tạo   Xác   Giao  Hoàn   
  đơn   nhận  hàng  thành  

● Completed: solid primary bg
◉ Current: primary bg + glowing ring shadow
○ Pending: gray border, empty
```

---

## 13. Admin Dashboard

### Stat Cards

```
┌─ Dash Card ──────────────────────────┐
│  ┌──────┐                            │
│  │ ICON │  TỔNG DOANH THU            │
│  │ 52px │  125,000,000₫              │
│  │ grad │  ↑ so với tháng trước       │
│  └──────┘                            │
│  Hover: translateY(-2px) + shadow     │
└───────────────────────────────────────┘
```

4 stat cards: Tổng doanh thu, Doanh thu hôm nay, Tổng đơn hàng, Đơn hôm nay

### Charts (Chart.js 4.4.7)

| Chart               | Type      | Dữ liệu              |
| -------------------- | --------- | --------------------- |
| Doanh thu 30 ngày    | Line      | Revenue + Order count  |
| Trạng thái đơn hàng | Doughnut  | 6 statuses, cutout 60% |
| Sản phẩm bán chạy   | Bar+Line  | Quantity + Revenue     |

### Color scheme cho charts

```javascript
// Doughnut: 6 màu theo trạng thái
'#F59E0B'  // Pending (amber)
'#3B82F6'  // Confirmed (blue)
'#8B5CF6'  // Processing (purple)
'#06B6D4'  // Shipping (cyan)
'#10B981'  // Delivered (green)
'#EF4444'  // Cancelled (red)

// Tooltip
backgroundColor: '#1E293B'
cornerRadius: 8
```

### Admin Tables

```css
.table-custom thead {
  background: linear-gradient(135deg, #4F46E5, #6366F1);
  color: white;
  font-size: 0.85rem;
  text-transform: uppercase;
  letter-spacing: 0.5px;
}

.table-custom tbody tr:hover {
  background: #F8FAFC;
}
```

### SignalR Notifications (Real-time)

```
Hub: /hubs/admin
Event: "NewOrder"
Payload: { orderId, customerName, total, time }

Notification bell:
┌─ Dropdown (340px) ───────────┐
│  📢 Thông báo                 │
│  ├── Đơn hàng mới #42       │
│  │   Nguyễn Văn A            │
│  │   5,490,000₫ - 14:30      │
│  ├── Đơn hàng mới #41       │
│  │   ...                     │
│  └── Max 20 items, scrollable│
└───────────────────────────────┘

+ Toast notification bottom-right
+ Audio beep (oscillator 800Hz, 200ms)
Badge counter: red circle, reset on click
```

---

## 14. Dark Mode

### Toggle

- Icon: `bi-moon-stars` (light) ↔ `bi-sun-fill` (dark)
- Persist: `localStorage.setItem('theme', 'dark')`
- Attribute: `<html data-theme="dark">`

### CSS Variable Overrides

```css
[data-theme="dark"] {
  --bg:             #0F172A;    /* Slate-900 */
  --surface:        #1E293B;    /* Slate-800 */
  --text:           #E2E8F0;    /* Slate-200 */
  --text-secondary: #94A3B8;
  --text-muted:     #64748B;
  --border:         #334155;    /* Slate-700 */
}
```

### Các thành phần được override

- Cards, Forms, Inputs, Tables
- Navbar, Footer
- Breadcrumbs, Filter sidebar
- Reviews section
- Category cards, Info pages
- Modals, Dropdowns
- Alerts, Pagination
- Skeleton loaders

---

## 15. Responsive Design

### Breakpoints (Bootstrap 5)

| Breakpoint | Width   | Thay đổi chính                           |
| ---------- | ------- | ----------------------------------------- |
| xs         | < 576px | Full-width columns, stacked layout         |
| sm         | ≥ 576px | Product grid 2 cột                         |
| md         | ≥ 768px | Font-size 16px, forms side-by-side         |
| lg         | ≥ 992px | Navbar expand, sidebar visible, 4-col grid |
| xl         | ≥ 1200px| Wider product grid                         |

### Mobile Adaptations

| Component         | Desktop           | Mobile              |
| ------------------ | ----------------- | -------------------- |
| Hero               | 5rem padding      | 3rem padding         |
| Hero heading       | 2.75rem           | 2rem                 |
| Banner carousel    | 350px min-height  | 220px min-height     |
| Banner title       | 2.5rem            | 1.5rem               |
| Banner content     | 3rem padding      | 1.5rem padding       |
| Product grid       | 4 columns         | 2 columns            |
| Page header        | flex row           | flex column, gap     |
| Compare table      | Full width         | Horizontal scroll    |
| Compare FAB        | Hidden             | 56px fixed circle    |
| Filter sidebar     | Sticky sidebar     | Collapsed/stacked    |

---

## 16. Animation & Transition

### CSS Transitions

```css
--transition: all 0.2s ease;
```

| Animation         | Duration | Trigger     | Effect                              |
| ------------------ | -------- | ----------- | ----------------------------------- |
| Card hover         | 200ms    | `:hover`    | `translateY(-2px)` + shadow upgrade  |
| Image zoom         | 400ms    | Card hover  | `scale(1.08)` on product image       |
| Button hover       | 200ms    | `:hover`    | Colored box-shadow glow              |
| Nav link hover     | 200ms    | `:hover`    | White bg 15%, opacity 1              |

### CSS Keyframe Animations

```css
@keyframes scaleIn {
  0%   { transform: scale(0); opacity: 0; }
  50%  { transform: scale(1.2); }
  100% { transform: scale(1); opacity: 1; }
}
/* → Checkout success checkmark icon */

@keyframes slideInRight {
  from { transform: translateX(100%); opacity: 0; }
  to   { transform: translateX(0); opacity: 1; }
}
/* → Toast notifications */

@keyframes heartPulse {
  0%   { transform: scale(1); }
  50%  { transform: scale(1.3); }
  100% { transform: scale(1); }
}
/* → Wishlist heart button */

@keyframes shimmer {
  0%   { background-position: -200px 0; }
  100% { background-position: calc(200px + 100%) 0; }
}
/* → Skeleton loading placeholders, 1.5s infinite */
```

---

## 17. Hệ thống thông báo

### Toast Notifications

```css
#toastContainer {
  position: fixed;
  bottom: 20px;
  right: 20px;
  z-index: 9999;
}

.toast-notification {
  min-width: 300px;
  padding: 1rem 1.25rem;
  border-radius: var(--radius-sm);
  animation: slideInRight 0.3s ease;
  box-shadow: var(--shadow-lg);
}
```

| Loại       | Left border      | Background      | Icon                           |
| ---------- | ----------------- | --------------- | ------------------------------ |
| `success`  | 4px `#10B981`     | `#D1FAE5`       | `bi-check-circle-fill`         |
| `error`    | 4px `#EF4444`     | `#FEE2E2`       | `bi-x-circle-fill`             |
| `warning`  | 4px `#F59E0B`     | `#FEF3C7`       | `bi-exclamation-triangle-fill` |
| `info`     | 4px `#06B6D4`     | `#CFFAFE`       | `bi-info-circle-fill`          |

- Auto-dismiss: 5 giây
- Close button (×) manual dismiss
- Gọi qua JS: `showToast('Thông báo', 'success')`

### Server-side Alerts (TempData)

- Auto-dismiss sau 6 giây (JS)
- Left border accent, icon phù hợp

---

## 18. Thư viện & Công nghệ

### Local Libraries (`wwwroot/lib/`)

| Thư viện                       | Mục đích                       |
| ------------------------------- | ------------------------------ |
| Bootstrap 5.x                   | Grid, components, utilities    |
| jQuery                          | DOM manipulation               |
| jQuery Validation               | Client-side form validation    |
| jQuery Validation Unobtrusive   | MVC integration                |

### CDN Libraries

| Thư viện              | Version | URL / Mục đích                              |
| ---------------------- | ------- | -------------------------------------------- |
| Bootstrap Icons        | 1.11.3  | Icon system (`bi bi-*`)                      |
| Chart.js               | 4.4.7   | Admin dashboard charts                       |
| SignalR                 | 8.0.7   | Real-time admin notifications                |

### Custom Files

| File                          | Dòng    | Mục đích                    |
| ------------------------------ | ------- | ---------------------------- |
| `wwwroot/css/site.css`         | ~1.900  | Toàn bộ custom CSS          |
| `wwwroot/js/site.js`           | —       | JS utilities & interactions  |

---

## 19. Danh sách Views

### Storefront (35 views)

| #  | View                                  | Mô tả                              |
| -- | ------------------------------------- | ----------------------------------- |
| 1  | `Shared/_Layout.cshtml`               | Layout chính                        |
| 2  | `Shared/Error.cshtml`                 | Trang lỗi                          |
| 3  | `Shared/_ValidationScriptsPartial`    | jQuery Validate                     |
| 4  | `Shared/Components/Cart/Default`      | Cart badge ViewComponent            |
| 5  | `Home/Index.cshtml`                   | Trang chủ (hero + banners + SP)     |
| 6  | `Home/About.cshtml`                   | Giới thiệu                         |
| 7  | `Home/Faq.cshtml`                     | Câu hỏi thường gặp                 |
| 8  | `Home/Privacy.cshtml`                 | Chính sách bảo mật                  |
| 9  | `Home/ShippingPolicy.cshtml`          | Chính sách vận chuyển               |
| 10 | `Home/ReturnPolicy.cshtml`            | Chính sách đổi trả                  |
| 11 | `Products/Index.cshtml`               | Danh sách SP + filter sidebar       |
| 12 | `Products/Details.cshtml`             | Chi tiết SP + reviews               |
| 13 | `Products/Create.cshtml`              | Tạo SP mới                          |
| 14 | `Products/Edit.cshtml`                | Sửa SP                              |
| 15 | `Products/Delete.cshtml`              | Xóa SP                              |
| 16 | `Cart/Index.cshtml`                   | Giỏ hàng                            |
| 17 | `Checkout/Index.cshtml`               | Thanh toán (3 bước)                 |
| 18 | `Checkout/Confirmation.cshtml`        | Xác nhận đơn                        |
| 19 | `Checkout/Success.cshtml`             | Đặt hàng thành công                 |
| 20 | `Orders/Index.cshtml`                 | Danh sách đơn hàng                  |
| 21 | `Orders/Details.cshtml`               | Chi tiết đơn hàng                   |
| 22 | `Account/Login.cshtml`                | Đăng nhập                           |
| 23 | `Account/Register.cshtml`             | Đăng ký                             |
| 24 | `Account/Profile.cshtml`              | Hồ sơ + thẻ thành viên             |
| 25 | `Account/MyOrders.cshtml`             | Đơn hàng của tôi                    |
| 26 | `Account/OrderDetails.cshtml`         | Chi tiết đơn (customer view)        |
| 27 | `Account/AccessDenied.cshtml`         | Từ chối truy cập                    |
| 28 | `Compare/Index.cshtml`                | So sánh sản phẩm                   |
| 29 | `Wishlist/Index.cshtml`               | Yêu thích                           |
| 30 | `PaymentSimulator/BankGateway.cshtml` | Giả lập cổng thanh toán            |

### Admin Area (16 views)

| #  | View                                    | Mô tả                    |
| -- | --------------------------------------- | ------------------------- |
| 1  | `Admin/Shared/_AdminLayout.cshtml`      | Layout Admin              |
| 2  | `Admin/Dashboard/Index.cshtml`          | Bảng điều khiển + charts  |
| 3  | `Admin/Orders/Index.cshtml`             | Quản lý đơn hàng         |
| 4  | `Admin/Orders/Details.cshtml`           | Chi tiết đơn              |
| 5  | `Admin/Orders/PrintInvoice.cshtml`      | In hóa đơn               |
| 6  | `Admin/Users/Index.cshtml`              | Quản lý người dùng       |
| 7  | `Admin/Users/EditRole.cshtml`           | Phân quyền               |
| 8  | `Admin/Categories/Index.cshtml`         | Danh sách danh mục       |
| 9  | `Admin/Categories/Create.cshtml`        | Tạo danh mục             |
| 10 | `Admin/Categories/Edit.cshtml`          | Sửa danh mục             |
| 11 | `Admin/Banners/Index.cshtml`            | Danh sách banner         |
| 12 | `Admin/Banners/Create.cshtml`           | Tạo banner               |
| 13 | `Admin/Banners/Edit.cshtml`             | Sửa banner               |
| 14 | `Admin/Reviews/Index.cshtml`            | Kiểm duyệt đánh giá     |

---

## 20. Icon System

Sử dụng **Bootstrap Icons** (`bi bi-*`) toàn bộ project.

### Phân loại theo chức năng

| Nhóm            | Icons                                                                   |
| ---------------- | ----------------------------------------------------------------------- |
| **Navigation**   | `bi-house-door`, `bi-headphones`, `bi-box-seam`, `bi-cart3`, `bi-arrow-left-right`, `bi-heart`, `bi-speedometer2` |
| **Actions**      | `bi-eye`, `bi-pencil`, `bi-trash`, `bi-cart-plus`, `bi-plus-lg`, `bi-search`, `bi-funnel` |
| **Status**       | `bi-check-circle-fill`, `bi-exclamation-circle-fill`, `bi-x-circle-fill` |
| **Features**     | `bi-shield-check`, `bi-truck`, `bi-arrow-repeat`, `bi-headset`          |
| **Auth**         | `bi-person-circle`, `bi-box-arrow-in-right`, `bi-box-arrow-right`, `bi-person-plus`, `bi-lock` |
| **Membership**   | `bi-award`, `bi-award-fill`, `bi-gem`, `bi-trophy`                      |
| **Admin**        | `bi-grid-1x2`, `bi-cash-stack`, `bi-lightning-charge`, `bi-people`, `bi-graph-up`, `bi-pie-chart`, `bi-bell` |
| **Dark mode**    | `bi-moon-stars` ↔ `bi-sun-fill`                                        |
| **Tech specs**   | `bi-disc`, `bi-lightning`, `bi-volume-up`, `bi-soundwave`, `bi-bluetooth`, `bi-battery-full`, `bi-feather`, `bi-earbuds`, `bi-droplet` |

---

## Tổng kết

TaiNgheVN sử dụng thiết kế **Indigo theme** hiện đại với:

- ✅ **Design System** nhất quán qua CSS Custom Properties
- ✅ **Dark Mode** hoàn chỉnh với `data-theme` toggle
- ✅ **Responsive** từ mobile đến desktop
- ✅ **~1.900 dòng CSS** tùy chỉnh trên nền Bootstrap 5
- ✅ **Bootstrap Icons** thống nhất toàn bộ
- ✅ **Real-time** notifications qua SignalR (Admin)
- ✅ **Interactive charts** qua Chart.js (Admin Dashboard)
- ✅ **Toast notification system** tùy chỉnh
- ✅ **Membership UI** với gradient cards theo tier
- ✅ **Smooth animations** (hover, pulse, slide, shimmer)
