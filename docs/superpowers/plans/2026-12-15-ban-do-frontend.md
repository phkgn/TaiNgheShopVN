# Bàn đo Frontend Rollout Plan

> Inline execution in the current session. Reference sample: `TaiNgheVN.Web/wwwroot/design-samples/02-ban-do.html`.

**Goal:** Replace the Listening Room layer with the Bàn đo design system on every production surface while keeping routes, hooks and logic intact.

**Architecture:** Rewrite the six shared CSS layers in dependency order (tokens → base → components → storefront → admin → print), then update the layouts, product card, home, detail, dashboard chart and standalone pages to use the new structure. Legacy `site.css` stays loaded first as a compatibility layer; new layers override it.

## Tasks

1. **Foundation** — `tokens.css`, `base.css`; layout font/theme wiring in `_Layout.cshtml` and `_AdminLayout.cshtml`; `TN` marks.
2. **Components + commerce views** — `components.css`; `_ProductCard.cshtml`; home bench hero; detail gallery stage/readout; catalog header kicker.
3. **Storefront shell & pages** — `storefront.css`; `_Layout` footer/nav details; auth/account/cart/checkout/compare/chat/lightbox/live search/compare bar.
4. **Admin console** — `admin.css`; `_AdminLayout` theme key/default & topbar; dashboard Chart.js bar styling.
5. **Standalone + style guide** — `print.css`; fonts in `PrintInvoice`/`BankGateway`; rewrite `design-system.html` for Bàn đo.
6. **Verification** — build, tests, route smoke, CSS class coverage, Playwright multi-width/theme/admin checks, axe, e2e regression, final screenshot review.

## Review focus

- Dark admin `.text-dark`, `.bg-light`, Bootstrap utilities and badges must stay readable with dark tokens.
- Primary button contrast in dark theme (dark text on `#FF7A4D`).
- Razor compile safety in views with new C# blocks (Home, _ProductCard, Details).
- Cache: ASP.NET response caching serves stale CSS/HTML on 5037 until restart; restart before QA.
- All JS hooks/IDs/forms stay unchanged (`#liveSearchInput`, `.js-add-cart-form`, `.js-wishlist-toggle`, `[data-quickview-url]`, `#minicartOffcanvas`, `#themeToggle`, admin sidebar/notif hooks, variant/gallery handlers).
