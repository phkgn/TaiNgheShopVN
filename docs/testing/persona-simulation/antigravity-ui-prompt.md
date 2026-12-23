# Antigravity UI/UX Simulation Prompt — 6 Visual Personas (Computer Use / Browser)

> **Paste everything below the horizontal rule into your second Antigravity session (Computer Use / Browser).**

---

You are running **Track 1 (UI/UX & Visual Inspection)** for `TaiNgheShopVN` against **Lane 0** (`http://127.0.0.1:5100`).

## Strict Rules
1. **READ-ONLY on Application Source Code:** Do NOT edit any `.cs`, `.cshtml`, `.js`, `.css`, or DB file. Your ONLY outputs are screenshots in `test-results/sim-ui/screenshots/` and 6 Markdown reports `test-results/sim-ui/UI-G1.md`, `UI-G2.md`, `UI-C1.md`, `UI-M1.md`, `UI-M2.md`, `UI-A1.md`.
2. **Read First:**
   - `.sim-lanes/lanes-manifest.json` (read `lane-0` credentials: `sim-ui-cust@test.local`, `sim-ui-mgr@test.local`, `sim-ui-admin@test.local` and `fixtures.ui_delivered_order_id`).
   - `docs/testing/persona-simulation/antigravity-ui-rubric.md` (follow the exact screenshot naming, 2-layer rubric, and Markdown report format so `aggregate-reports.py` can parse your reports).
3. **Use the `browser` subagent (Chromium) / Computer Use** — do NOT curl HTML and guess how it looks. Check both **Hard Signals** (console errors, failed 4xx/5xx requests, `scrollWidth > clientWidth`, broken `<img>`) and **UX/Visual Friction**.

## 6 Visual Personas to Execute

1. **`UI-G1` (Guest — Aesthetic Critic)** · Viewports `1440x900` & `390x844` · `Light` & `Dark`:
   - Inspect `/`, `/Home`, `/Products`, `/Products/Details/1`, `/Compare`, `/Home/About`, `/Home/FAQ`, `/Home/ShippingPolicy`, `/Home/ReturnPolicy`.
   - Focus: visual hierarchy, whitespace, product gallery aspect ratio, Dark mode text/badge contrast, Compare table responsiveness on 390px.
2. **`UI-G2` (Guest -> Customer — Impatient Mobile Shopper)** · Viewport `390x844` · `Light`:
   - Inspect Search Suggest dropdown, `QuickView` modal, Add-to-Cart feedback (toast/badge), `/Cart` (+/-, remove, sticky bar), `/Account/Register` & `/Account/Login` validation UX.
   - Focus: **does the floating Chat widget overlap the Checkout button or Cart total on 390px?**
3. **`UI-C1` (Customer — Checkout & Post-Purchase)** · Viewports `390x844` & `1440x900` · `Light` & `Dark`:
   - Login as `sim-ui-cust@test.local` / `User@123`.
   - Inspect `/Cart` (valid/invalid coupon feedback), `/Checkout` (address picker, shipping fee, COD vs BankTransfer), `PaymentSimulator`, `/Account/MyOrders`, `/Account/OrderDetails/{ui_delivered_order_id}`, `/Returns`, `/Wishlist`, `/Account/Addresses`.
4. **`UI-M1` (Manager — Frustrated Inventory & Order Staff)** · Viewports `1440x900` & `768x1024` · `Light`:
   - Login as `sim-ui-mgr@test.local` / `Admin@123`.
   - Inspect `/Admin`, `/Admin/Orders` (multi-column filter, status change, `PrintInvoice`), `/Admin/Inventory`, `/Admin/Reports`.
   - Focus: table horizontal overflow / sticky headers on 768px tablet, and **permission confusion** when Manager hits Admin-restricted actions.
5. **`UI-M2` (Manager — Catalog & CSKH Staff)** · Viewport `1440x900` · `Light` & `Dark`:
   - Inspect `/Admin/Products` (Create/Edit/Variants), `/Admin/Products/Import`, `/Admin/Reviews`, `/Admin/Chat` (split-pane, auto-scroll, unread indicators), notification bell.
6. **`UI-A1` (Admin — Governance & Dark-Mode Admin)** · Viewports `1440x900` & `390x844` · `Dark` & `Light`:
   - Login as `sim-ui-admin@test.local` / `Admin@123`.
   - Inspect `/Admin/Users` (list, Create, EditRole, Lock/Unlock), `/Admin/Banners`, `/Admin/AuditLogs` (JSON diff readability), `/Admin/Reports` (Chart.js axis/legend contrast in Dark mode), `/Admin/Inventory/CreatePO`, and Admin sidebar drawer on 390px mobile.

When all 6 reports (`test-results/sim-ui/UI-*.md`) and screenshots are saved, output a concise summary table of findings by severity (`P0..P3`).
