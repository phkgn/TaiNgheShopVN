---
description: Quy chuẩn Design System & Style Guide nội bộ cho dự án TaiNgheVN, trích xuất trực tiếp từ http://localhost:5037/tasteskill-clone/index.html. Bắt buộc tuân thủ khi thiết kế hoặc chỉnh sửa mọi trang storefront.
---

# TaiNgheVN — Internal Design System Rule

> **Source of Truth:** `TaiNgheVN.Web/wwwroot/tasteskill-clone/index.html`
> **Phạm vi áp dụng:** Toàn bộ trang Storefront (`/`, `/Products`, `/Products/Details`, `/Cart`, `/Checkout`, `/Compare`, `/Account/*`, `/Home/*`). Admin console giữ nền Midnight Navy tối đồng bộ cùng hệ token.

---

## 1. Design Concept & Visual Direction

- **Phong cách chủ đạo:** **Atmospheric Glassmorphism × Editorial Hairline Minimalism × Tactile 3D Hardware Craft**.
- **Vibe tổng thể:** Sắc nét, có chiều sâu quang học và mang chất thiết bị âm thanh hi-fi (tham chiếu Apple, Teenage Engineering, Linear, tasteskill.dev). Không dùng kiểu card e-commerce viền xám đặc hay template Bootstrap đại trà.
- **Nhịp tương phản (Light–Dark Rhythm):**
  - **Nền chính (Light Storefront Only — không bật Dark Mode cho storefront):** Giấy xanh băng sáng `#F3F7FC`, phía sau luôn có 1 lớp **glare 7 màu xoay mờ** (`.prism-glare`) khúc xạ nhẹ qua các lớp kính.
  - **Các mốc neo thị giác tối (`#030816` Midnight Navy + SVG Film Grain):** Hero sky, Dark Feature / Membership Pass (`.tc`), Flagship Bento, Light-Flood kết trang, Footer.
- **Khoảng trắng & Mật độ thông tin:**
  - Section padding chuẩn `72px 0` (desktop), `40–56px 0` (storefront dense sections).
  - Tiêu đề section căn giữa `max-width: 58ch`, `margin-bottom: 40px`; đoạn mô tả giới hạn `50–52ch`.
- **Phân cấp thị giác (Visual Hierarchy — 4 tầng):**
  1. `Eyebrow` (Mono 12px uppercase, `#0066CC` trên nền sáng / `#A5E6FF` trên nền tối).
  2. `Display Heading` (`Plus Jakarta Sans` 600–700, tracking âm `-0.03em` đến `-0.042em`, line-height nén `1.02–1.14`).
  3. `Primary Interactive Surface` (1 CTA Neon Cyan `#2EC8FF` trên nền tối hoặc Midnight Navy `#071126` trên nền sáng).
  4. `Supporting Meta / Specs` (Mono `tabular-nums` độ mờ `56–64%`).

---

## 2. Design Tokens

### 2.1 Color Palette (Neon Dark Blue System)

| Vai trò | Token | Hex / RGBA | Ghi chú sử dụng |
| :--- | :--- | :--- | :--- |
| **Primary Dark / Deep Ink** | `--ink-deep` | `#020714` / `#030816` | Nền Hero top, `.tc`, Light-Flood night, Footer, chữ trên nút `#38D2FF` |
| **Primary Ink** | `--ink` | `#061024` | Chữ tiêu đề chính (contrast 18.2:1 trên `#FFFFFF`) |
| **Secondary Navy** | `--ink-2` / `--rust` | `#071636` / `#0B2A6B` | Điểm dừng chuyển sắc Hero sâu (`0% → 28% → 56%`) giữ độ tương phản cao sau chữ trắng |
| **Accent Primary (Light BG)** | `--label` / `--accent` | `#0055D4` (hover `#0041A8`) | Royal Cobalt — eyebrow, link, CTA trên nền sáng (contrast 6.6:1, đạt WCAG AA+) |
| **Accent Focus / Active** | `--focus` / `--orange` | `#0055D4` / `#0095FF` | `:focus-visible` (`2px solid`), glow xanh neon |
| **Accent Hot (Dark BG CTA)** | `--orange-hot` | `#38D2FF` | Electric Cyan — CTA chính trên nền tối (`color: #020714`, contrast 11.9:1) |
| **Accent Ice Highlight** | `--peach` | `#A5E6FF` | Eyebrow trên nền tối, viền specular kính tối |
| **Background Primary (60%)** | `--cream` / `--bench` | `#F6F9FD` | Nền `<body>` cool porcelain sáng sạch, chống chói |
| **Background Sunken** | `--sunk` | `#E3ECF8` | Nền phụ lõm (chip spec, badge muted) |
| **Surface Elevated** | `--surface` / `--panel` | `#FFFFFF` / `#EEF4FB` | Card nội dung, ô lưới hairline |
| **Text Secondary / Muted (30%)** | `--text-2` / `--text-3` | `#1E2F4D` / `#475B7A` | Body copy (12.8:1) & metadata/caption (6.7:1) — tuyệt đối không dùng alpha mờ thấp gây mỏi mắt |
| **Hairline Divider** | `--hair` | `rgba(6,16,36,0.09)` | Đường kẻ `1px` giữa các ô lưới liền khối |

**Atmospheric Gradients & Glare:**
- **Hero Sky:** `linear-gradient(180deg, #030816 0%, #0A1C42 22%, #0D327D 48%, #0066E6 64%, #00A8FF 76%, #99E2FF 89%, #F3F7FC 100%)`
- **Studio Stage BG:** `linear-gradient(180deg, #8FDCFF 0%, #C9EEFF 55%, #EEF8FF 100%)` (lớn) / `linear-gradient(180deg, #ECF5FE 0%, #E1EFFD 100%)` (card nhỏ)
- **7-Color Prismatic Glare (`.prism-glare::before`):** `conic-gradient` 7 sắc (`rgba(255,77,109,.34)` → `(255,159,28,.32)` → `(255,224,66,.30)` → `(20,235,155,.35)` → `(0,178,255,.40)` → `(58,98,245,.38)` → `(199,118,255,.32)`), `filter: blur(105px) saturate(155%)`, `opacity: 0.87`, `animation: prismOrbit 14s ease-in-out infinite`.

### 2.2 Typography Scale

- **Sans (`--font-sans`):** `"Be Vietnam Pro", ui-sans-serif, system-ui, -apple-system, "Segoe UI", sans-serif` (`400, 500, 600, 700, 800` — thiết kế tối ưu dấu tiếng Việt, body `500`, heading `700–800`)
- **Mono (`--font-mono`):** `"JetBrains Mono", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace` (`500, 600`) + `font-variant-numeric: tabular-nums`

| Role | Size | Weight | Line-Height | Letter-Spacing |
| :--- | :--- | :--- | :--- | :--- |
| **Hero H1** | `clamp(40px, 6vw, 82px)` | `600` | `1.02` | `-0.042em` |
| **Light-Flood / Outro H2** | `clamp(34px, 5.4vw, 72px)` | `700` | `1.04` | `-0.04em` |
| **Section H2** | `clamp(30px, 3.8vw, 44px)` | `600` | `1.08` | `-0.035em` |
| **Feature / Card H3** | `clamp(20px, 2.6vw, 32px)` | `600–700` | `1.14–1.25` | `-0.025em` to `-0.03em` |
| **Body** | `16px` (`clamp(15.5px, 1.4vw, 18.5px)` cho lede) | `400` | `1.55` | `-0.01em` |
| **Card Body / FAQ** | `14.5px` | `400` | `1.55` | `-0.01em` |
| **Eyebrow / Kicker** | `11.5px–12px` (Mono, uppercase) | `600` | `1.0` | `+0.06em` to `+0.08em` |
| **Price / Metric** | `20px–40px` (Mono, `tabular-nums`) | `700–800` | `0.95–1.1` | `-0.025em` to `-0.04em` |
| **Footer Wordmark** | `calc(100cqw / 5.4)` | `700` | `0.92` | `-0.042em` |

### 2.3 Spacing, Grid, Radii & Elevation

- **Containers:** `.wrap` = `min(100% - 48px, 880px)` (nội dung đọc/FAQ/form); `.wrap--wide` = `min(100% - 48px, 1080px)` (hero frame, bento, slider, footer).
- **Grid Gaps:** `1px` cho Hairline Matrix (`.sponsors-box`, `.faq-grid`, `.mini-specs`); `18px–22px` cho Bento / Benefit / Feature cards; `14px` cho Stream pills.
- **Border Radius Scale:**
  - `999px`: Pills, badges, stream items
  - `9px–13px`: Buttons (`13px`), Tab chip (`9px`), Utility pills (`11px`), Nav CTA (`11px`)
  - `15px–20px`: Floating Navbar (`16px`), Inner studio stage (`15px–20px`), 3D Membership Pass (`22px`)
  - `22px–28px`: Hairline Matrix (`22px`), Liquid Glass Benefit (`26px`), Showcase Outer Frame (`26px`), Dark Feature Card `.tc` (`28px`)
- **Borders & Shadows:**
  - Hairline ring: `--ring: 0 0 0 1px rgba(3, 8, 22, 0.07)`
  - Card resting: `--shadow-card: var(--ring), 0 1px 2px rgba(3, 8, 22, 0.04), 0 18px 40px -28px rgba(8, 38, 102, 0.26)`
  - Card hover lift: `--shadow-lift: var(--ring), 0 2px 4px rgba(3, 8, 22, 0.06), 0 26px 52px -24px rgba(8, 38, 102, 0.36)`
  - SVG Grain overlay (`--grain`): `feTurbulence baseFrequency=".85" numOctaves="2"`, `mix-blend-mode: overlay`, `opacity: 0.12` (sáng) / `0.16–0.22` (tối).

---

## 3. Component Patterns & Feature Design

| Component | Cấu trúc & Kích thước | Phối màu & Vật liệu | Trạng thái (Hover / Focus / Active) |
| :--- | :--- | :--- | :--- |
| **Floating Adaptive Glass Navbar (`.nav` / `.site-header`)** | `position: fixed; top: 16–18px; left: 50%; translateX(-50%)`; `height: 50–54px`; `border-radius: 16px`; không dài hết màn hình. | 2 lớp pseudo `::before` (Dark Smoked `rgba(3,8,22,0.48)`, `blur(14px) saturate(140%)`, specular `inset 0 1px rgba(165,230,255,0.18)`) & `::after` (Frosted Milk `rgba(255,255,255,0.78)`). | Tự chuyển sáng/tối theo nền; cuộn xuống (`y > 160`) tự thu lên (`data-tucked="true"`); link vẽ gạch chân `scaleX(0→1)`. |
| **Buttons (`.btn`)** | `height: 46px` (chính) / `36px` (nav/sm); `padding: 0 20px`; `border-radius: 13px`; `font: 600 15px`. | `.btn--white`: `#2EC8FF` nền, `#030816` chữ, inner highlight `inset 0 0 8px 1px rgba(255,255,255,0.58)`. `.btn--smoked`: `rgba(3,8,22,0.44)` + `blur(12px)`. `.btn--ink`: `#071126` → hover `#0066CC`. | `:active { transform: translateY(1px) scale(0.985) }`; icon mũi tên `translateX(3px)` khi hover; `:focus-visible` outline `2px solid #0080FF`. |
| **Frosted Tabs + 3D Showcase Frame (`.tabs` + `.work-frame`)** | `.tabs` (`padding: 4px; border-radius: 13px`) + `.tabs-chip` trượt tuyệt đối. `.work-frame` (`padding: 6px; border-radius: 26px`) kéo ngược lên Hero (`margin-top: -232px`). | Nền kính mờ `rgba(255,255,255,0.66)` + `blur(16px)` bọc ruột trắng `border-radius: 20px` chia 2 cột `1.08fr / 0.92fr`. | Đổi tab trượt chip `520ms --ease-expo`, ảnh lau theo hướng (`clip-path: inset(...)`); scroll 0→340px làm phẳng `rotateX(24deg→0)` & `scale(0.86→1)`. |
| **Hairline Matrix Box (`.sponsors-box`, `.faq-grid`, `.mini-specs`)** | Container `border-radius: 22px; overflow: hidden; background: var(--hair); gap: 1px`. | Ô con nền `#FFFFFF`, không có border riêng. | Hover ô chuyển nền `#F7FBFF`, chữ đậm `#071126`. |
| **Liquid Glass Benefit Cards (`.benefit-card`)** | Grid 2×2 `gap: 20px`; `padding: 28px; border-radius: 26px`; thanh tiến độ `2.5px` ở cạnh trên. | Gradient trong mờ `rgba(255,255,255,0.56 → 0.24)` + `blur(26px) saturate(185%)` + viền `rgba(255,255,255,0.72)` + specular `inset 0 1.5px 0 rgba(255,255,255,0.88)`. | Hover hiện vầng sáng lỏng `::after` theo con trỏ (`--mx`, `--my`); scroll điều khiển độ trượt & độ dài thanh tiến độ (`--bp`). |
| **Continuous Marquee & L2R Stream (`.hp-marquee`, `.stream-wrap`)** | Track nhân đôi 2 bộ để lặp vô tận; `mask-image` mờ 2 mép `7–8%`. | `.hp-slide` (`264px`) hoặc `.stream-item` (`border-radius: 999px` kèm ảnh tròn `38px`). | Hover toàn khối `animation-play-state: paused`; thẻ nâng `-2px` đến `-5px`. |
| **3D Holographic Membership Pass (`.mem-card`)** | Tỷ lệ thẻ vật lý `1.62 / 1` (`max-width: 410px; border-radius: 22px; perspective: 1100px`) + 3 nút chọn hạng bên dưới. | 3 chất liệu riêng (`bronze` Obsidian, `silver` Titanium, `gold` Neon Cobalt) + lớp `.mem-foil` (`mix-blend-mode: screen`) + `.mem-sheen`. | Đứng yên tự lơ lửng 3D (`memIdleFloat 6.5s`); rê chuột nghiêng `rotateX(±9deg) rotateY(±11deg)` + dịch foil; bấm đổi hạng lật 3D spring `520ms`. |
| **Light-Flood + Rising Footer Wordmark (`.lf-scene`, `.fs-word`)** | `.lf-scene` cao `220vh` với `.lf-sticky` (`100svh`); `.fs-word-wrap` có `overflow: clip`. | Scrub nền mượt Ice Paper → Neon Blue → `#030816` nối liền Footer có `.fs-glow` thở `9s`. | Cuộn tới cuối trang kích hoạt `is-risen` làm từng ký tự `.fs-char` trồi lên `translateY(112% → 0)` cách nhau `48ms`. |

---

## 4. Motion & Micro-interactions

- **Easing Curves chuẩn:**
  - `--ease-expo: cubic-bezier(0.16, 1, 0.3, 1)` — chuyển động chính (reveal, tab chip, 3D settle, word rise).
  - `--ease-quart: cubic-bezier(0.25, 1, 0.5, 1)` — chuyển động phụ.
- **Lenis Inertial Scroll:** `lerp: 0.08`, `wheelMultiplier: 0.95`, `touchMultiplier: 1.0`, `smoothWheel: true` (sweetspot: `lerp` 0.08–0.1, `wheelMultiplier` 0.9–1.0 — không vượt 1.1 vì gây cảm giác vọt/overshoot). Bắt buộc `lenis.stop()` khi mở modal/offcanvas và đặt `data-lenis-prevent` cho vùng cuộn nội bộ.
- **Scroll Inertia & Parallax:** `[data-vel-tilt]` nghiêng `skewY` tối đa `±1.2deg` theo `smoothVel`; ảnh trong `.feature-art` / `.ts-feature-art` dịch chuyển parallax `±26px`; 4 khối `.ts-feature` trượt xen kẽ từ trái (`-68px`) cho khối lẻ và từ phải (`+68px`) cho khối chẵn (`860ms --ease-expo`).
- **Page-Leave Outro đã gỡ khỏi storefront** (chặn điều hướng 840ms + phủ trang đích 440ms làm chậm phễu mua hàng).
- **Home → Products CTA transition (thử nghiệm trên nhánh `feat/home-products-transition`, `css/page-transition.css`):** Cross-document View Transitions native (`@view-transition { navigation: auto; }`), chỉ load ở Home & Products qua section `Styles`; chỉ áp cho `.btn-hero-neon` trên Home. Click CTA **không `preventDefault`**: JS lưu tâm nút vào sessionStorage, trình duyệt điều hướng ngay; trang đích đọc tâm nút trong `<head>`, phủ trắng từ paint đầu, rồi `::view-transition-new(root)` mở bằng `clip-path: circle()` 520ms từ tâm nút; 5 vòng sóng cyan/trắng (`pt-ring-1..5`) bay ra đồng thời; sau khi transition xong, màn trắng mờ dần 300ms và `.catalog-page` trồi lên 14px + fade 420ms. Các link khác Home ↔ Products dùng crossfade nhẹ 180–220ms. Tôn trọng `prefers-reduced-motion`; trình duyệt không hỗ trợ View Transitions chỉ thấy màn trắng mờ dần.
- **Accessibility:** `@media (prefers-reduced-motion: reduce)` bắt buộc tắt mọi keyframes, tắt Lenis và hiện tức thì mọi phần tử `.reveal` / `.fs-char`.

---

## 5. Multi-page Consistency Rules (Do's & Don'ts)

### Nên làm (Do's)
1. **Trang con luôn gắn `body.page-inner` (`padding-top: 88px`)** để Floating Navbar ở chế độ Frosted Milk không che tiêu đề hoặc breadcrumb.
2. **Dùng đúng 1 trong 3 kiểu container bề mặt:** Crisp White Card (`border: 0; border-radius: 22px; box-shadow: var(--shadow-card)`), Hairline Matrix (`gap: 1px; background: var(--hair)`), hoặc Liquid Glass (`blur(24–26px) saturate(185%)` + specular top border).
3. **Thích ứng lưới theo số lượng dữ liệu thật:** Nếu chỉ có 2–3 sản phẩm (sale, so sánh, giỏ hàng ít món), dùng **Split Stage 2 cột rộng** hoặc **Asymmetric Bento** thay vì lưới 4 cột để trống nửa màn hình.
4. **Dùng `tabular-nums` (`.mono`)** cho mọi giá tiền, số lượng, mã đơn, thông số kỹ thuật và bộ đếm.
5. **Tái sử dụng đúng pattern theo chức năng:**
   - `/Products`: Filter rail + studio product cards bo `22px` không kẻ vạch cứng + pointer spotlight.
   - `/Products/Details`: Frosted Tabs chọn biến thể/thông số + Hairline Spec Matrix + Bệ ảnh studio `border-radius: 18px`.
   - `/Cart` & `/Checkout`: Hairline summary box + nút Midnight Navy `#071126` / Neon Blue `#0066CC` + bước thanh toán rõ ràng.
   - `/Account/Profile`: Tái sử dụng trực tiếp **3D Membership Pass (`.mem-card`)** theo hạng thực tế của user.
   - `/Home/About` & `/Home/Faq`: Alternating Feature Bento (`.feature` / `.feature.flip`) & 2-Column Hairline FAQ (`.faq-grid`).

### Tránh làm (Don'ts)
1. **Không dùng thanh điều hướng kéo dài 100% mép màn hình** hoặc gắn thêm `.utility-bar` cắt ngang đỉnh Hero.
2. **Không thêm Dark Mode cho storefront** và **không dùng màu tím/cam** làm màu thương hiệu (7 màu chỉ được phép nằm trong lớp glare mờ `.prism-glare`).
3. **Không dùng emoji hoặc dấu chấm trang trí (`•`, `·` thừa, `.stock-dot`)** — dùng dấu gạch dài `—` hoặc `/` làm ngăn cách.
4. **Không dùng card viền xám dày (`border: 1px solid #ccc`), nút viền Bootstrap cũ, hay các thanh progress-bar kiểu SaaS/AI slop.**
5. **Không dùng `overflow: hidden` trên `.site-header`** (sẽ cắt mất live-search dropdown, menu tài khoản và mobile drawer) và không để text trắng trên nền trắng khi mở mobile drawer trên Hero tối.
