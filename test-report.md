# TaiNgheVN — E2E Test Report

**Date:** 2026-11-11  
**Environment:** local `http://localhost:5037`, ASP.NET Core 8 MVC, SQLite dev DB  
**Plan:** `test-plan.md`  
**Method:** 4 role-based sub-agents (Guest/Auth, Customer Commerce, Admin/Manager, Security) + coordinator regression. Each fix was rebuilt, then the affected cases were re-tested.

---

## 1. Summary

| Agent | Scope | PASS | Fixed & re-tested | Remaining |
|---|---|---:|---:|---:|
| A — Guest/Auth | G01–G15 | 13 | 2 | 0 |
| B — Customer Commerce | C01–C25 | 22 | 3 | 0 |
| C — Admin/Manager | A01–A35 | 33 | 2 (+1 SW follow-up) | 0 |
| D — Security | S01–S15 | 14 | 1 | 0 |
| Coordinator | R01–R15 | 15 | — | 0 |

**Result: 96 tested cases pass, 23 bugs fixed and re-tested, 0 unresolved functional blockers.**

Admin 2FA was temporarily disabled for the test window (it blocks automated admin login) and is **verified restored** (`TwoFactorEnabled=1`, live login now redirects to `/Account/LoginWith2fa`). Dev DB was backed up before testing and restored after, then the product-image reference fixes were re-applied; `PRAGMA integrity_check` returns `ok`.

---

## 2. Bugs found and fixed

| # | Bug | Root cause | Fix | Re-test |
|---|---|---|---|---|
| 1 | Login blocked by client validation unless “Ghi nhớ đăng nhập” checked | `asp-for` on non-nullable `bool` emitted `data-val-required` | `Views/Account/Login.cshtml`: plain checkbox + hidden `false` | PASS (browser, JS on) |
| 2 | Visiting `EnableAuthenticator` reset an active authenticator key | `ResetAuthenticatorKeyAsync` on every GET | `AccountController`: create key only when missing | PASS (key stable on reload) |
| 3 | Duplicate-email error shown twice | Identity returned both `DuplicateEmail` and `DuplicateUserName` | De-duplicate errors before `AddModelError` | PASS (once) |
| 4 | 404 had a 0-byte body | No status-code re-execute | `Program.cs` + `HomeController.Error` + `ErrorViewModel` + `Error.cshtml` | PASS (friendly 404) |
| 5 | `/Products?page=99` showed an empty grid | Page not clamped | `ProductsController`: clamp page to total pages | PASS (page 7, 3 cards) |
| 6 | Broken product images (`p26`, `p37`, stale gallery GUIDs) | DB references wrong extension/deleted files | Dev DB image URLs corrected; invalid gallery rows removed | PASS (all 57 detail images 200) |
| 7 | Adding a second variant of the same product returned 500 | Unique `(UserCartId, ProductId)` constraint; always inserted | `CartController`: remove conflicting variant first | PASS (200) |
| 8 | Checkout displayed a shipping fee in the total but order/gateway charged goods only | JS used `grandWithShip`; province not posted | `Checkout/Index`: ship shown as pay-on-delivery, excluded from online total | PASS (224,100₫ = order total) |
| 9 | New orders were saved `Confirmed`; customer cancel unreachable, Admin Pending flow dead | `PlaceOrder` forced `Confirmed` | Orders now `Pending`; Success/Confirmation show real status | PASS (Pending → cancel) |
| 10 | Reviews auto-published and out-of-range ratings silently clamped | `IsApproved=true`, `Math.Clamp` | `IsApproved=false`; rating must be 1–5 | PASS (pending, 99 rejected) |
| 11 | Variant products could be added with `variantId=0` at base price | No variant-required guard | `CartController`: reject missing variant | PASS (message + valid add) |
| 12 | Wishlist “move all” silently skipped variant products | Only non-variant cards have add forms | Label/toast now state “sản phẩm có sẵn” + count needing variant | PASS |
| 13 | Reset recovery codes signed the user out before showing new codes | Security-stamp refresh invalidated cookie | `RefreshSignInAsync` before redirect | PASS (codes page renders) |
| 14 | Wrong-type / >5 MB upload returned 500 + stack trace | Storage threw `ArgumentException` | Controller validation (`UploadValidator` / `TrySaveUploadAsync`) for products + banners | PASS (200 validation error) |
| 15 | Notification badge stayed stale after “mark all read” | Service worker served `/Admin/...Json` cache-first, ignoring `no-store`; layout also lacked direct local refresh | `sw.js` bypasses `/Admin`, `/api`, `/hubs`, `/Account`, `/Checkout`, `/Chat`, `*Json`; cache v3; CSRF tokens added to mark-read POSTs | PASS (badge 1→0 with SW active) |
| 16 | Inventory adjust had no UI | Redesign dropped the form | Admin-only adjust form + variant picker in `Inventory/Index` | PASS (adjust + log + audit) |
| 17 | Deleting a product left gallery files on disk | Only main image deleted | Load `ProductImages`, delete each file | PASS (main + 2 gallery removed) |
| 18 | CSV exports lacked UTF-8 BOM | `Encoding.UTF8.GetBytes` without preamble | Prepend `UTF8.GetPreamble()` in orders/coupons/subscribers | PASS (`EF BB BF`) |
| 19 | Anonymous webhook could expose order status using hardcoded secret | Hardcoded secret + returned order state | Config `Payment:WebhookSecret`, constant-time compare, return `{success:true}` only | PASS (wrong 401, correct ack only) |
| 20 | `PaymentStatus` returned 302 HTML for JSON callers | `Forbid()` | Return 403 JSON for non-owner | PASS (403 JSON) |
| 21 | Missing security headers | No header middleware | `Program.cs`: nosniff, X-Frame-Options, Referrer-Policy, Permissions-Policy, CSP | PASS |
| 22 | CSRF missing on admin notification POSTs | No antiforgery attribute/token | `[ValidateAntiForgeryToken]` + token in admin layout fetch | PASS (badge still updates) |
| 23 | Lockout copy claimed “5 minutes” for a 100-year admin lock | Hardcoded copy | Generic lockout messages | PASS (copy) |

---

## 3. Verification evidence

### Build / tests

```text
dotnet build TaiNgheVN.sln
Build succeeded.
0 Warning(s)
0 Error(s)

dotnet test TaiNgheVN.sln
Passed! - Failed: 0, Passed: 24, Skipped: 0, Total: 24
```

### Route smoke (guest)

`scripts/ui-smoke.ps1` — **23/23 routes PASS** (storefront, auth redirects, API, admin redirects, design system).

### Targeted fix smoke

`scripts/e2e-fixes-smoke.ps1` — **9/9 PASS**:

- 404 status + friendly body
- `/Products?page=99` clamp
- `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, CSP
- webhook wrong secret → 401
- AVIF asset → 200

### Commerce regression

`scripts/e2e-commerce-regression.py`:

```json
{
  "variant_guard": {"success": false, "message": "Vui lòng chọn biến thể sản phẩm."},
  "variant_add": {"success": true},
  "checkout_total": "224,100₫",
  "checkout_ship_note": true,
  "place_order": {"success": true, "orderId": 62},
  "order_db": {"Status": "Pending", "Total": 249000, "DiscountedTotal": 224100},
  "cancel_button": true,
  "order_after_cancel": {"Status": "Cancelled"},
  "review_created": {"Rating": 5, "IsApproved": 0},
  "rating_out_of_range_rejected": true,
  "notif_cache_control": "no-store, no-cache, must-revalidate",
  "inventory_adjust_form": true,
  "csv_bom": true
}
```

### Re-tests

| Agent | Re-test result |
|---|---|
| A | 5/5 PASS: RememberMe login, duplicate email once, authenticator key stable, friendly 404, page clamp |
| B | 6/6 PASS: checkout total, Pending+cancel, review pending, variant guard, recovery codes, mobile |
| C | 5/6 initially; A28 failed due service worker; after `sw.js` bypass + cache v3: badge 1→0 with SW active |
| D | 5/5 PASS: upload validation (products/banners), webhook, headers/status pages, IDOR, PaymentStatus 403 |

### Console / network

Headless Chromium, 0 exceptions / 0 unexpected HTTP errors on:

`/Home`, `/Products`, `/Products/Details/1`, `/Cart`, `/Account/Login`, `/Admin`, `/Admin/Orders`, and the friendly 404 page.

### Customer chat (SignalR) — extra case added during cleanup

Guest/customer widget was not covered by A–D, so the coordinator tested it at the end:

```json
{
  "fab": true,
  "hubState": "Connected",
  "last": {
    "id": 8,
    "senderName": "Phan Gia Khang",
    "isFromAdmin": false,
    "isMine": true,
    "message": "QA chat roundtrip",
    "time": "19:55 11/11"
  },
  "count": 8
}
```

`SendMessage` + `MarkRead` over `/hubs/chat` and `GET /Chat/History` all work; the test message was deleted afterwards (ChatMessages back to 7 seed rows).

### A28 service-worker evidence

```text
before: { sw: true, badge: "1", hidden: false, csrf: true }
markStatus: 200
after:  { badge: "0", hidden: true, apiCount: 0,
          cacheControl: "no-store, no-cache, must-revalidate" }
```

---

## 4. Remaining decisions / non-blocking issues

| # | Issue | Recommendation |
|---|---|---|
| 1 | Shipping fee is displayed as “thanh toán khi nhận hàng” and not charged online; adding it to the order would need an `Order.ShippingFee` column/migration | Decide whether to add the column and charge shipping online, or keep pay-on-delivery |
| 2 | Dashboard “Khách hàng”/conversion rate counts all Identity users including Admin/Manager, producing unrealistic percentages | Redefine metric to count role `Customer` only |
| 3 | Product Create form cannot add variants (only Edit can) | Add variant editor to Create, or document the two-step flow |
| 4 | Deleted product images can still be served up to 1 hour from response/static cache | Accept for dev; use cache-busting or shorter cache for `user-uploads` in production |
| 5 | Banners are Admin-only; initial role matrix incorrectly marked Manager allowed | Matrix corrected; no code change |
| 6 | `/api/nope` returns empty 404, and `PaymentStatus` for a nonexistent order returns 200 `{success:false}` | Improve API ProblemDetails consistency in a later pass |
| 7 | `/Account/OrderDetails` status copy uses “Chờ xử lý” in one place; automated check matched the badge instead | No functional issue |

---

## 5. Test data & cleanup

Before testing:

- Backed up `TaiNgheVN.Web/TaiNgheVN.db` to `TaiNgheVN.db.e2e-backup`.
- Temporarily disabled admin 2FA for automated admin login.

After testing (performed):

1. Stopped the app.
2. Deleted `TaiNgheVN.db`, `TaiNgheVN.db-wal`, `TaiNgheVN.db-shm`, then restored `TaiNgheVN.db` from `TaiNgheVN.db.e2e-backup`.
   - Note: the first restore attempt copied only `.db` and left a stale `-wal`, which made SQLite replay old frames and corrupt the file (`database disk image is malformed`). Deleting the sidecar files before copying fixed it. If you restore again, remove `-wal`/`-shm` first.
   - Consequence: one demo order created earlier the same day (#37, `khach@tainghe.vn`) was not inside the snapshot and is gone.
3. Re-applied image fixes: product 26 → `p26-truthear-hexa.webp`, product 37 → `p37-jbl-aero.jpg`, deleted stale `ProductImages` rows 1–5.
4. Verified and restarted the app.

Verified state after cleanup:

```text
PRAGMA integrity_check                  -> ok
AspNetUsers LIKE 'qa-%'                 -> 0
admin@tainghe.vn TwoFactorEnabled       -> 1   (login now redirects to /Account/LoginWith2fa)
admin LockoutEnd                        -> NULL
Orders                                  -> 36  (pre-test snapshot)
Products                                -> 57
Reviews / ReturnRequests                -> 3 / 1 (seed)
product 26 / 37 image files on disk     -> both exist
```

Post-cleanup regression on the restored DB:

```text
dotnet build  -> Build succeeded. 0 Warning(s), 0 Error(s)
dotnet test   -> Passed! Failed: 0, Passed: 24, Skipped: 0, Total: 24
ui-smoke.ps1  -> 23/23 routes PASS
e2e-fixes-smoke.ps1 -> 9/9 PASS
57/57 product detail pages 200, 57/57 images 200, ids 58-60 correctly 404
customer login -> 302 "/" ; /Account/Profile 200 ; /Account/MyOrders 200
console/network: 0 exceptions, 0 unexpected HTTP errors on Home/Products/Detail/Cart/Login
```

---

## 6. Commands

```powershell
dotnet build TaiNgheVN.sln --nologo --verbosity minimal
dotnet test TaiNgheVN.sln --nologo --verbosity minimal
dotnet run --project TaiNgheVN.Web --urls "http://localhost:5037" --no-launch-profile
& .\scripts\ui-smoke.ps1
& .\scripts\e2e-fixes-smoke.ps1
python scripts\e2e-commerce-regression.py
```

Agent evidence:

- `test-results/agent-a.md`, `agent-a-retest.md`
- `test-results/agent-b.md`, `agent-b-retest.md`, `test-results/agent-b-shots/`
- `test-results/agent-c.md`, `agent-c-retest.md`, `test-results/_agent-c/shots/`
- `test-results/agent-d.md`, `agent-d-retest.md`, `test-results/evidence/agent-d/`
