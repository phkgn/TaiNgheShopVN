# Frontend redesign — implementation notes

This branch is mid-redesign. The new visual layer is already in place:

- `wwwroot/css/tokens.css`
- `wwwroot/css/base.css`
- `wwwroot/css/components.css`
- `wwwroot/css/storefront.css`
- `wwwroot/css/admin.css`
- `wwwroot/css/print.css`

`site.css` is still loaded first as a legacy layer, then the new files override it. Do **not** delete `site.css` yet.

## Rules for page agents

1. **Do not edit shared files** unless explicitly assigned:
   - `Views/Shared/_Layout.cshtml`
   - `Areas/Admin/Views/Shared/_AdminLayout.cshtml`
   - `wwwroot/css/tokens.css`, `base.css`, `components.css`, `storefront.css`, `admin.css`
   - `wwwroot/js/site.js`
   - `Views/Shared/_ProductCard.cshtml`
2. Prefer the new semantic classes:
   - Storefront: `.site-nav`, `.container-narrow`, `.home-hero`, `.category-strip`, `.home-section`, `.product-grid`, `.catalog-layout`, `.filter-rail`, `.detail-layout`, `.cart-layout`, `.checkout-layout`, `.auth-page`, `.account-layout`, `.account-nav`, `.compare-wrap`, `.info-page`.
   - Components: `.btn`, `.btn-primary`, `.btn-secondary`, `.btn-ghost`, `.btn-sm`, `.icon-btn`, `.form-control`, `.form-select`, `.form-label`, `.card`, `.panel`, `.badge`, `.data-table`, `.spec-table`, `.price`, `.price--lg`, `.rating`, `.qty`, `.segmented`, `.timeline`, `.empty-state`, `.pagination`.
   - Admin: `.admin-page-head`, `.admin-toolbar`, `.admin-card`, `.admin-table`, `.admin-form`, `.admin-stat-grid`, `.admin-stat`, `.admin-grid`, `.admin-chart`, `.admin-detail-grid`, `.admin-chat`.
3. Do **not** add new inline `style="..."` attributes. If a value is not covered by a class, use a Bootstrap utility (`d-flex`, `gap-2`, `mt-4`, `col-lg-6`) rather than inline CSS.
4. Do **not** add emoji. Use Bootstrap Icons (`bi bi-*`) only.
5. Do **not** add gradients, glows, hover lift, image zoom, marquee, ken burns, or looping animation.
6. Keep all `asp-*` tag helpers, form names, `id`s and `data-*` hooks used by JS. If you remove an inline script, make sure the global handlers in `site.js` still work.
7. Keep route/action names unchanged. This is a view-layer redesign only.
8. Use Vietnamese labels; sentence case. Currency `₫`; dates `dd/MM/yyyy`.

## Global JS hooks already available

- `#liveSearchInput`, `#liveSearchDropdown` — live search.
- `.js-add-cart-form` — global AJAX add-to-cart handler.
- `.js-wishlist-toggle[data-product-id]` — global wishlist toggle.
- `[data-quickview-url]` — quick view modal.
- `#minicartOffcanvas`, `#minicartItemsContainer`, `#minicartTotal` — mini cart.
- `#themeToggle`, `#themeToggleIcon` — storefront theme.
- `#adminMenuToggle`, `#adminSidebar`, `#adminOverlay` — admin mobile sidebar.
- `#adminThemeToggle`, `#adminThemeIcon` — admin theme.
- `#notifBell`, `#notifBadge`, `#notifDropdown` — admin notifications.

## Build / check

```powershell
dotnet build TaiNgheVN.sln --nologo --verbosity minimal
```

Screenshots are captured with Edge headless:

```powershell
& "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --headless=new --disable-gpu --hide-scrollbars --window-size=1440,1100 --screenshot="C:\Users\khang\AppData\Local\Temp\opencode\tnvn-shots\page.png" "http://localhost:5037/..."
```

Run the app with:

```powershell
$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet run --project TaiNgheVN.Web --urls "http://localhost:5037" --no-launch-profile
```
