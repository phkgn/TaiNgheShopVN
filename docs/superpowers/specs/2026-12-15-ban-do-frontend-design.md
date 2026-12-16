# Bàn đo — Frontend Design System Rollout

**Status:** approved by user ("bản 2"). **Scope:** every storefront, account, commerce, standalone payment/invoice and admin page.

## Intent

Apply the **Bàn đo** direction from `wwwroot/design-samples/02-ban-do.html` across the real Razor application without changing routes, form fields, tag helpers, anti-forgery tokens, data-* hooks or business logic.

## Visual contract

- **World:** audio measurement bench / calibration sheet / dark operations console.
- **Palette:** bench `#F2F2EE`, surface `#FFFFFF`, panel `#FAFAF7`, sunken `#E7E7E1`, ink `#151819`, ink-2 `#42494B`, ink-3 `#5A6264` (darkened from sample for ≥4.5:1 on sunken), line `#D5D6CF`, line-strong `#B4B7AF`, accent `#BF3E18`, accent hover `#9E3012`, accent soft `#FAEBE4`. Semantic: success `#1E6B4A`, warning `#8A5A12`, danger `#A32B2B`, info `#225F82`.
- **Dark / console theme:** bench `#141819`, surfaces `#1B2123` / `#171C1E`, line `#293033`, ink `#F0F1EC`, accent `#FF7A4D`, accent text `#141819` on bright accent (contrast), semantic light variants. Storefront defaults light (`tainghevn-theme`), admin defaults dark (`tainghevn-admin-theme`) — separate keys so toggling one does not flip the other.
- **Type:** Space Grotesk (display, 500/600), IBM Plex Sans (body 400/500/600), IBM Plex Mono (data, SKU, prices meta, labels). Google Fonts loaded by layouts; CSP already allows Google Fonts CSS/font hosts.
- **Geometry:** 4px controls, 6px panels/cards, 2px tags; 1px hairline borders; no hue gradients, glows, blobs, hover lift, image zoom or looping motion.
- **Signature:** 8px ruler ticks on product stages (home hero, detail gallery), mono SKU/readout rows, dark console admin, `TN` square brand mark, burnt-orange primary action.

## Surface rules

- **Storefront shell:** dark utility strip (mono), white nav with `TN` mark, system search with `/` keycap, dark cart button, bench footer with four columns.
- **Home:** bench hero (stage with ruler, product image, 4 real spec readouts; buy-side copy, price, trust facts), category tab strip, deal/featured cards, trust panels, dark membership console band, brand index, newsletter panel.
- **Product card:** 1:1 image field with discount tag, wishlist + quick view icon actions, brand, Space Grotesk name, mono spec summary derived from real `TechSpecsJson`, stock dot with real count, price, one outline CTA.
- **Catalog:** 248px filter rail + 3-column dense data cards, mono toolbar, pagination.
- **Detail:** 7/5 bench layout: gallery stage with ruler + meta bar + spec readout strip; buy box with price, variant controls, CTAs, facts; spec tables, reviews, related cards; sticky mobile buy bar.
- **Cart / checkout / auth / account / info / compare / wishlist:** shared bench panels, mono labels, orange primary action, dark summary accents where useful, full state coverage (empty/error/success).
- **Admin:** dark console shell — 248px rail with grouped nav + active orange bar, 56px topbar, stat rows (Space Grotesk numbers), bordered panels, dense tables, badges with text + dot, forms, chat, detail grids. Light theme remains available via toggle.
- **Standalone:** bank gateway panel and print invoice use the same tokens/fonts/mark.

## Non-goals

- No controller/service/database changes, no route changes, no feature additions, no JS behavior rewrites except theme key/default, chart styling and minor inline-style cleanup.
- No edits to `wwwroot/design-samples/` samples (kept as approved reference).

## Verification

- `dotnet build` and `dotnet test` clean.
- `scripts/ui-smoke.ps1` all routes pass.
- Playwright: console errors/network failures, broken images, horizontal overflow at 1440/768/390/320 on representative pages, light/dark theme checks, admin pages authenticated, print invoice, bank gateway.
- axe-core on home, products, detail, cart, login, admin dashboard; contrast audit on custom tokens.
- Existing e2e regression script passes.
