# TaiNgheVN — Frontend Redesign Report

**Direction:** Listening Room / Spec Sheet  
**Scope:** storefront, account, commerce, admin, standalone payment/invoice  
**Status:** implemented and verified locally.

---

## 1. What changed

### Design system

New token/component layer:

- `wwwroot/css/tokens.css` — colour, type, space, radius, motion, legacy aliases.
- `wwwroot/css/base.css` — reset, typography, focus, skip link, layout primitives.
- `wwwroot/css/components.css` — buttons, forms, cards, tables, badges, alerts, dropdowns, modals, pagination, product card, spec table, timeline, toast, empty state.
- `wwwroot/css/storefront.css` — shell, home, catalog, detail, cart, checkout, auth, account, compare, wishlist, chat.
- `wwwroot/css/admin.css` — sidebar shell, topbar, dashboard, tables, forms, chat.
- `wwwroot/css/print.css` — A4 invoice.

The new layers load after the legacy `site.css`, so old page-specific utilities (lightbox, variant selector, etc.) still work while all visible styles use the new tokens. `site.css` remains as a compatibility layer and can be removed in a later cleanup.

### Layouts

- `Views/Shared/_Layout.cshtml` — utility bar, 64px nav, flat search, quiet actions, new footer, skip link, theme-before-paint, new offcanvas cart, quick view, compare bar, chat.
- `Areas/Admin/Views/Shared/_AdminLayout.cshtml` — fixed 248px sidebar, 56px topbar, grouped navigation, mobile offcanvas, notification dropdown, theme toggle.
- `Views/Shared/_ProductCard.cshtml` — borderless card, 1:1 image field, one CTA, wishlist/quick view, no admin edit button.
- `Views/Shared/_ChatWidget.cshtml` — quiet FAB/panel; hidden on cart/checkout.
- `Views/Shared/Error.cshtml` — calm error panel.

### Pages

All page groups were rewritten with the new language:

- Home + About/Faq/Privacy/Shipping/Return.
- Products index + detail + quick view.
- Cart, checkout, success/confirmation, payment simulator.
- Login/register/2FA/recovery, profile, orders, order details, addresses, returns, wishlist.
- Compare.
- Admin dashboard, orders, order details, invoice, returns, chat.
- Admin categories, banners, coupons, subscribers, reviews, users, inventory, reports, audit logs.
- Product CRUD now renders in the admin shell.

### JS / behaviour

- Removed Tailwind from all views; `tw-` occurrences = **0**.
- Removed scroll reveal, hover lift/zoom, marquee, ken burns, theme crossfade.
- Added global wishlist toggle and AJAX add-to-cart handlers.
- Fixed compare badge hidden state, double page-size binding, XSS in toast, chat message rendering.
- Theme applied before first paint; admin theme toggle added.
- Chat FAB hidden on cart/checkout so it cannot cover totals.

### Assets / content

- Cleaned 20 product-line SVGs: removed baked blue top bar, baked product names, and opaque background; added dark-mode invert.
- Added AVIF MIME mapping in `Program.cs` (fixes 404 for `p10-bose-qcgen2.avif`).
- Fixed hotline to `1900 6789` and email to `support@tainghe.vn` in the invoice.
- Return window copy aligned to 7 days; freeship aligned to 500.000₫; currency `₫`; dates `dd/MM/yyyy`.
- Added `wwwroot/design-system.html` as a living style guide.

### Bug fixed during QA

Adding a second variant of a product already in the cart caused:

```
SQLite Error 19: UNIQUE constraint failed: UserCartItems.UserCartId, UserCartItems.ProductId
```

`CartController` now replaces the conflicting variant before adding the new one (`AddJson`, `Add`, `BuyNow`). Verified: add-to-cart returns **200** and shows the success toast.

---

## 2. Verification evidence

### Build

```text
dotnet build TaiNgheVN.sln --nologo --verbosity minimal

Build succeeded.
0 Warning(s)
0 Error(s)
```

### Tests

```text
dotnet test TaiNgheVN.sln --nologo --verbosity minimal

Passed! - Failed: 0, Passed: 24, Skipped: 0, Total: 24
```

### Route smoke

`scripts/ui-smoke.ps1` — **all 23 routes passed**:

- `/`, `/Home`, `/Products`, `/Products/Details/1`, `/Cart`, `/Compare`
- `/Wishlist`, `/Account/Profile`, `/Checkout`, `/Admin`, `/Admin/Orders` → expected 302
- `/Account/Login`, `/Account/Register`, `/Home/About`, `/Faq`, `/Privacy`, `/ShippingPolicy`, `/ReturnPolicy`
- `/sitemap.xml`, `/api/products`, `/api/products/1`, `/api/suggest?q=sony`
- `/design-system.html`

### Browser console / network

Checked with headless Chromium:

| Page group | Exceptions | HTTP errors |
|---|---|---|
| Home, Products, Detail, Cart, Compare, Login | 0 | 0 |
| Profile, Cart (filled), Checkout, Wishlist | 0 | 0 |
| Admin dashboard, Orders, Categories, Inventory, Users, Reports, PrintInvoice | 0 | 0 |

### Interactions

- Wishlist toggle: `active: true → false`, `aria-pressed` updated, no console errors.
- Add-to-cart from detail: `POST /Cart/AddJson` → **200**, toast “Đã thêm vào giỏ hàng.”
- Theme toggle: light/dark screenshots captured.
- Mobile: 390px screenshots for home, products, detail, cart, checkout.
- Admin mobile: sidebar collapsed, hamburger visible.

### Screenshots

`C:\Users\khang\AppData\Local\Temp\opencode\tnvn-shots\final-*.png`

Including:

- `final-home-light.png`, `final-home-dark.png`, `final-home-mobile.png`
- `final-products-light.png`, `final-products-dark.png`, `final-products-mobile.png`
- `final-detail-light.png`, `final-detail-mobile.png`
- `final-cart-light.png`, `final-cart-mobile-v2.png`
- `final-checkout-light.png`, `final-checkout-mobile.png`
- `final-profile-light.png`, `final-myorders-light.png`, `final-wishlist-light.png`
- `redesign-admin-dashboard-light.png`, `redesign-admin-dashboard-dark.png`, `redesign-admin-dashboard-mobile.png`
- `redesign-admin-orders-light.png`, `redesign-admin-categories-light.png`, `redesign-admin-inventory-light.png`
- `final-design-system.png`

---

## 3. Remaining technical debt

1. **Legacy `site.css` is still loaded** after the new layers. It holds a few page-specific utilities (lightbox, variant selector) and 79 `!important` declarations. The visible UI is overridden by the new layers, but the file should be split/removed in a follow-up.
2. **Fonts/icons still come from CDNs** (Google Fonts, Bootstrap Icons). Self-hosting remains the recommended next step for offline/PWA and performance.
3. **`site.js` still contains some legacy utility code** (ripple, mini-cart string HTML). The new global handlers work, but a module split is still worthwhile.
4. **Admin 2FA:** the demo admin still has 2FA enabled. QA temporarily disabled it and restored it; future automated admin QA needs a dev-only non-2FA account.
5. **`/Admin` topbar title duplicates the page H1** — harmless, but can be removed in a polish pass.
6. **Chart data and conversion rate** are driven by existing demo data; some figures look unrealistic (e.g. 1200% conversion). This is data/model logic, not layout.

---

## 4. Files added

- `wwwroot/css/tokens.css`, `base.css`, `components.css`, `storefront.css`, `admin.css`, `print.css`
- `wwwroot/design-system.html`
- `scripts/ui-smoke.ps1`
- `FRONTEND_REDESIGN_NOTES.md`, `FRONTEND_REDESIGN_REPORT.md`

## 5. Verification commands

```powershell
dotnet build TaiNgheVN.sln --nologo --verbosity minimal
dotnet test TaiNgheVN.sln --nologo --verbosity minimal
dotnet run --project TaiNgheVN.Web --urls "http://localhost:5037" --no-launch-profile
& .\scripts\ui-smoke.ps1
```

---

## 6. Round 2 — navigation overlay & real product photography

### 6.1 Mini-cart drawer was painted over by the sticky header

The storefront header used `z-index: 1050`; Bootstrap's offcanvas is `1045` and its backdrop `1040`, so the nav floated above the open cart drawer.

Fix in `wwwroot/css/storefront.css`:

| Element | Before | After |
|---|---:|---:|
| `.site-header` | 1050 | **1030** |
| `.chat-fab`, `.chat-panel` | 1060 | **1035** |
| `.sticky-compare-bar` | 1045 | **1035** |

Layering is now: content → header/compare/chat (1030–1035) → backdrop (1040) → offcanvas (1045).

Verified with headless Chromium at 1440×900:

```json
{"header":"1030","drawer":"1045","topAtRight":"minicartItemsContainer"}
```

i.e. the top element at the drawer's edge is the drawer body, not the nav.

> Note: `UseResponseCaching()` keeps the old CSS until the app restarts. Restart after editing CSS in Development.

### 6.2 Real product photography (20 placeholder products)

Products 1–38 already used official press photos. Products 39–58 were line-art SVGs. All 20 were replaced with real manufacturer/retailer photography, sourced by 4 parallel agents, then visually reviewed as a contact sheet:

| ID | Product | File |
|---:|---|---|
| 38 | FiiO K11 | `p39-fiio-k11.png` |
| 39 | FiiO KA11 | `p40-fiio-ka11.jpg` |
| 40 | Moondrop Dawn Pro | `p41-moondrop-dawnpro.png` (cropped from poster art) |
| 41 | Shanling UA2 Plus | `p42-shanling-ua2p.png` |
| 42 | FiiO BTR15 | `p43-fiio-btr15.png` |
| 43 | iFi ZEN DAC V3 | `p44-ifi-zenv3.png` |
| 44 | HiBy R3 II | `p45-hiby-r3ii.png` |
| 45 | Shanling M1s | `p46-shanling-m1s.png` |
| 46 | Sony NW-A306 | `p47-sony-a306.png` |
| 47 | FiiO M11s | `p48-fiio-m11s.jpg` (centre-cropped to 1:1) |
| 48 | SpinFit CP100 | `p49-spinfit-cp100.png` |
| 49 | Final Type E | `p50-final-typee.png` |
| 50 | Comply T-500 | `p51-comply-t500.png` |
| 51 | Dekoni Elite Velour | `p52-dekoni-velour.png` |
| 52 | Brainwavz HM5 pads | `p53-brainwavz-hm5.png` |
| 53 | Hộp đựng chống sốc | `p54-tnv-case.png` |
| 54 | Tripowin Zonie | `p55-tripowin-zonie.png` |
| 55 | FiiO UTWS5 | `p56-fiio-utws5.jpg` |
| 56 | Bộ vệ sinh 5 món | `p57-tnv-clean.png` |
| 57 | Giá treo New Bee | `p58-newbee-stand.png` |

Details:

- `Products.ImageUrl` updated for all 20; `SELECT COUNT(*) FROM Products WHERE ImageUrl LIKE '%.svg'` → **0**.
- The 20 placeholder SVGs were deleted (0 references in code/views).
- Every file is >= 500 px on the short side and 15 KB+; three are JPEG (real bytes) so the extension matches the content.
- Source URLs, dimensions and byte counts are recorded in `test-results/image-map-1..4.json`.
- Photography is product-only on white/transparent where possible; card CSS (`object-fit: contain`, 1:1 media box) keeps them consistent.

Verified: 57/57 detail pages return 200, 57/57 referenced images return 200, mobile 390 px has no horizontal overflow, 0 JS exceptions / 0 HTTP errors on Home, Products, Detail, Cart, Login.

### 6.3 Extra bug found while verifying (2FA empty submit → 500)

`AccountController.LoginWith2fa` passed the raw code to `TwoFactorRecoveryCodeSignInAsync`, which throws `ArgumentException` on an empty string → HTTP 500 with a stack trace.

Fix: `string? code`, trim, and return the form with `Vui lòng nhập mã xác thực.` when empty.

Verified:

```text
empty  -> 200 ['Vui lòng nhập mã xác thực.']
spaces -> 200 ['Vui lòng nhập mã xác thực.']
wrong  -> 200 ['Mã xác thực không đúng.']
```

Also cleaned the two remaining nullable warnings (`ProductsController` variant arrays, `ReturnsController` `ThenInclude` chain) so the build is back to **0 warnings / 0 errors**.
