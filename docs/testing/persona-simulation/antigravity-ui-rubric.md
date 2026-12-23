# Antigravity UI/UX & Visual Inspection Rubric (Track 1)

## 1. Two-Layer Evaluation Standard
Every finding MUST be grounded in observed DOM/screenshot evidence — vague remarks ("looks nice", "a bit messy") are rejected.

### Layer A — Hard Signals (Objective)
- Console errors / uncaught JS exceptions
- Failed network requests (HTTP 4xx/5xx on images, CSS, JS, fonts, API calls)
- Horizontal overflow: `document.documentElement.scrollWidth > document.documentElement.clientWidth`
- Broken images: `img.complete && img.naturalWidth === 0`

### Layer B — UX & Visual Categories
1. `Layout/Overflow` — clipped text, overlapping sticky bars/widgets, broken grids/tables on mobile/tablet
2. `Visual/Contrast` — unreadable text/badges/charts in Light or Dark mode, invisible focus rings
3. `Information Hierarchy` — primary CTA buried, unclear pricing/discount/stock status
4. `Form Friction` — unclear validation errors, lost input on error, excessive required fields
5. `Missing Feedback` — no loading state, no toast/badge update after Add-to-Cart / Wishlist / Save
6. `Permission Confusion` — Manager sees disabled/hidden controls or hits cryptic 404/403 without guidance
7. `Mobile Ergonomics` — tap targets too small, floating Chat widget covering Checkout/Total/CTA buttons

## 2. Severity Scale
- `P0`: Blocks core action (button covered/unclickable, page crash, form cannot submit)
- `P1`: Major layout break or severe UX confusion on primary flow
- `P2`: Noticeable visual defect, contrast issue, or friction that slows user down
- `P3`: Minor polish / alignment / spacing issue

## 3. Screenshot Naming Convention
Save screenshots under `test-results/sim-ui/screenshots/`:
`<ID>_<viewport>_<theme>_<slug>.png`
Example: `UI-G2_390x844_light_cart-chat-overlap.png`

## 4. Required Output Format (`test-results/sim-ui/<ID>.md`)
Each persona file MUST follow this exact structure so `scripts/sim/aggregate-reports.py` can parse it:

```markdown
# <ID> — <Persona Name>

- **Status**: `COMPLETED`
- **Target**: `http://127.0.0.1:5100`

## Findings

### [P1] [Mobile Ergonomics] Floating chat widget covers Checkout button on 390px
- **URL**: `/Cart`
- **Viewport/Theme**: `390x844` / `Light`
- **Screenshot**: `test-results/sim-ui/screenshots/UI-G2_390x844_light_cart-chat-overlap.png`
- **Hard Signals**: `scrollWidth=390, clientWidth=390, consoleErrors=0, failedRequests=0`
- **Impact**: User on 1-handed mobile cannot tap the sticky "Thanh toán" button without dismissing chat.
```
