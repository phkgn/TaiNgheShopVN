---
id: ARCH-MAP
type: architecture-map
severity: Info
status: audited
source_files:
  - TaiNgheVN.sln
  - TaiNgheVN.Core/TaiNgheVN.Core.csproj
  - TaiNgheVN.Infrastructure/TaiNgheVN.Infrastructure.csproj
  - TaiNgheVN.Web/TaiNgheVN.Web.csproj
  - TaiNgheVN.Tests/TaiNgheVN.Tests.csproj
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Repositories/Repository.cs
  - TaiNgheVN.Infrastructure/Services/SmtpEmailSender.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileEmailSender.cs
  - TaiNgheVN.Infrastructure/Services/LocalFileStorageService.cs
  - TaiNgheVN.Infrastructure/Services/MoMoPaymentService.cs
  - TaiNgheVN.Infrastructure/Services/MockPaymentService.cs
  - TaiNgheVN.Core/Entities/AppUser.cs
  - TaiNgheVN.Core/Entities/MembershipLevel.cs
  - TaiNgheVN.Core/Pricing/OrderMath.cs
  - TaiNgheVN.Core/Pricing/ShippingFeeCalculator.cs
  - TaiNgheVN.Web/Services/DbCartService.cs
  - TaiNgheVN.Web/Services/SessionCartService.cs
  - TaiNgheVN.Web/Services/StockService.cs
  - TaiNgheVN.Web/Services/SemanticSuggestService.cs
  - TaiNgheVN.Web/Services/SecurityGuards.cs
  - TaiNgheVN.Web/Services/JwtService.cs
  - TaiNgheVN.Web/Services/VnLocationsService.cs
  - TaiNgheVN.Web/Hubs/ChatHub.cs
  - TaiNgheVN.Web/Hubs/AdminHub.cs
  - TaiNgheVN.Web/Controllers/CheckoutController.cs
  - TaiNgheVN.Web/Controllers/CartController.cs
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Web/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Controllers/PaymentSimulatorController.cs
  - TaiNgheVN.Web/Controllers/Api/AuthApiController.cs
  - TaiNgheVN.Web/Controllers/Api/OrdersApiController.cs
  - TaiNgheVN.Web/Controllers/Api/ProductsApiController.cs
  - TaiNgheVN.Web/Controllers/Api/LocationsApiController.cs
  - TaiNgheVN.Web/Controllers/SuggestController.cs
  - TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs
  - TaiNgheVN.Web/Views/Cart/Index.cshtml
  - TaiNgheVN.Web/Views/Checkout/Index.cshtml
  - TaiNgheVN.Web/Views/Orders/Details.cshtml
  - TaiNgheVN.Web/Areas/Admin/Views/Orders/PrintInvoice.cshtml
  - TaiNgheVN.Web/Views/PaymentSimulator/BankGateway.cshtml
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Development.json
  - TaiNgheVN.Web/appsettings.Production.json
  - Dockerfile
tags:
  - audit/arch
  - audit/system-design
  - audit/architecture
---

# 01 — System Design Map (Kiến trúc thực tế)

> Đọc từ code/csproj/config (read-only). Claim trong README/PROJECT_OVERVIEW chỉ là **giả thuyết**. Nhãn: **[Verified]** = đọc trực tiếp file/symbol; **[Unverified/Assumed]** = suy luận, chưa chạy runtime.
> Liên kết: [[00-Audit-Dashboard]]

## 1. Tóm tắt

- Actual shape: **ASP.NET Core 8 MVC monolith** trong 1 process: Razor views + REST API + SignalR hubs + startup seeding; SQLite qua EF Core; không có background worker/service nào **[Verified]** (`Program.cs` không có `AddHostedService`/`BackgroundService`/Hangfire/Quartz — grep 0 hit).
- Dependency ở mức project đúng hướng `Web → Infrastructure → Core`, nhưng **Clean Architecture chỉ đúng trên csproj**: 26/33 controller/hub (kể cả `CheckoutController`, `Areas/Admin/Controllers/*`, `ChatHub`) inject `AppDbContext` trực tiếp và phần lớn business logic (checkout, stock, coupon, return, report) nằm trong `TaiNgheVN.Web` **[Verified]**.
- Pipeline, DI, cache, seeding đều tập trung trong một `Program.cs` 1091 dòng **[Verified]**.

## 2. Layer & project dependencies (thực tế)

| Project | Tham chiếu thực tế | Ghi chú |
| :--- | :--- | :--- |
| `TaiNgheVN.Core` | Không project ref; chỉ `Microsoft.Extensions.Identity.Stores` (`Core.csproj`) | `AppUser : IdentityUser` (`Core/Entities/AppUser.cs:6`) → Core gắn với Identity store package **[Verified]** |
| `TaiNgheVN.Infrastructure` | → `Core`; `Microsoft.AspNetCore.App` framework ref; EF Core Sqlite/SqlServer/Tools | Dùng `IWebHostEnvironment` (`LocalFileEmailSender.cs:16`, `LocalFileStorageService.cs:20`) → adapter tầng data phụ thuộc hosting ASP.NET **[Verified]** |
| `TaiNgheVN.Web` | → `Core` + `Infrastructure`; ClosedXML, QuestPDF, QRCoder, JwtBearer, Google/Facebook Auth, Swashbuckle | Chứa controllers, views, hubs, **và** services nghiệp vụ (`StockService`, `DbCartService`, `SemanticSuggestService`, `AuditLogger`, `ReportExporter`, `VnLocationsService`) **[Verified]** |
| `TaiNgheVN.Tests` | → `Core` + `Web` (không ref trực tiếp Infrastructure) | 11 file test, 97 `[Fact]/[Theory]` **[Verified]**; tổng số test thực chạy chưa xác minh **[Unverified/Assumed]** |

```mermaid
flowchart LR
  subgraph Client["Client"]
    Razor["Razor Views + inline JS"]
    SiteJs["wwwroot/js (site.js, chat.js, vn-location-picker.js)"]
    Mobile["Mobile / JWT client"]
  end

  subgraph Web["TaiNgheVN.Web"]
    MW["Middleware pipeline (Program.cs)"]
    MVC["MVC Controllers (Customer + Areas/Admin)"]
    API["REST API /api/*"]
    Hubs["SignalR ChatHub / AdminHub"]
    WebSvc["Web Services: DbCartService, StockService, SemanticSuggestService, AuditLogger, ReportExporter, SecurityGuards, JwtService, VnLocationsService"]
    Seed["Startup Migrate + Seed (Program.cs, DemoDataSeeder)"]
  end

  subgraph Infra["TaiNgheVN.Infrastructure"]
    Repos["ProductRepository / OrderRepository / Repository&lt;T&gt;"]
    DbCtx["AppDbContext + Migrations"]
    Adapters["LocalFileStorageService, SmtpEmailSender/LocalFileEmailSender, MoMoPaymentService, MockPaymentService"]
  end

  subgraph Core["TaiNgheVN.Core"]
    Entities["Entities (computed pricing/membership)"]
    Interfaces["Interfaces"]
    Pricing["Pricing: OrderMath, ShippingFeeCalculator"]
    CoreVal["Validation/Security: VnPhone, HtmlSanitizer"]
  end

  subgraph State["State & external"]
    Sqlite[("SQLite TaiNgheVN.db")]
    Mem["IMemoryCache"]
    Session["Session (cart/coupon)"]
    Files[("wwwroot/user-uploads, sent-emails")]
    MoMo["MoMo v2 API"]
    SMTP["SMTP"]
    VietQR["img.vietqr.io QR URL"]
  end

  Razor --> MW
  SiteJs --> MW
  Mobile --> API
  MW --> MVC & API & Hubs
  MVC --> WebSvc & Repos & DbCtx
  API --> WebSvc & Repos & DbCtx
  Hubs --> DbCtx
  MVC --> Mem & Session
  WebSvc --> Mem & Session & DbCtx
  Seed --> DbCtx
  Repos --> DbCtx --> Sqlite
  Web --> Infra --> Core
  Web --> Core
  Adapters --> Files & MoMo & SMTP
  WebSvc --> VietQR
```

## 3. DI registrations & lifetimes (`Program.cs`)

| Registration | Lifetime | Dòng | Ghi chú |
| :--- | :--- | :--- | :--- |
| `AddDbContext<AppDbContext>` → `UseSqlite(..., SplitQuery)` | Scoped | 37-38 | Không có interceptor/connection hook cho PRAGMA |
| `AddDataProtection().PersistKeysToFileSystem` | Singleton | 41-48 | Chỉ bật khi có `DataProtection:KeysPath` |
| `AddHealthChecks().AddCheck<DatabaseHealthCheck>` | Singleton | 59-60 | `/health` (`1069-1088`) |
| `AddRateLimiter` global/auth/checkout | Singleton | 64-109 | Policy gắn thủ công vào action (`EnableRateLimiting`) |
| `AddIdentity<AppUser, IdentityRole>` + EF stores + token providers | Scoped | 112-130 | Cookie `Identity.Application` mặc định |
| `IProductRepository` → `ProductRepository`, `IOrderRepository` → `OrderRepository`, `IFileStorageService` → `LocalFileStorageService` | Scoped | 185-187 | |
| `IPaymentGateway` → `MockPaymentService` | Scoped | 193 | **Không** gate theo môi trường; luôn trả success sau 1s (`MockPaymentService.cs:13-23`) |
| `AddHttpClient<IMoMoPaymentService, MoMoPaymentService>` | Transient (typed client), timeout 15s | 196-199 | |
| `LocalFileEmailSender` (concrete) + `IEmailSender` → `SmtpEmailSender` | Scoped | 204-205 | SMTP fallback sang file khi thiếu credentials (`SmtpEmailSender.cs:36-40`) |
| `AddMemoryCache()` | Singleton | 210 **và 232** | Đăng ký trùng 2 lần (idempotent, dư thừa) |
| `AddDistributedMemoryCache()` + `AddSession` | Singleton/… | 213-223 | Session 30 phút; `UseSession` ở dòng 523 |
| `ICartService` → `DbCartService` **và** `DbCartService` concrete | Scoped (2 descriptor) | 227-228 | 2 instance/scope (stateless nên hiện vô hại); `SessionCartService` không được đăng ký |
| `StockService`, `AuditLogger`, `ReportExporter`, `SemanticSuggestService` | Scoped | 229-233 | Business logic đặt trong Web |
| `JwtService`, `VnLocationsService` | Singleton | 234-235 | `VnLocationsService` load JSON 1 lần (`VnLocationsService.cs:36-80`) |
| `AddControllersWithViews()`, `AddSignalR()` | — | 327-328 | |
| JWT Bearer scheme `"Bearer"` | — | 239-267 | Chỉ thêm nếu `Jwt:Key` ≥ 32; fallback dev key ở Development |
| Google/Facebook OAuth | — | 270-304 | Chỉ thêm khi có đủ credentials |
| Swagger | — | 307-324, 377-385 | Chỉ Development |

Không có `AddAuthorization` policy tùy chỉnh; phân quyền dựa hoàn toàn vào `[Authorize(Roles=…)]` + middleware `SecurityGuards` **[Verified]**.

## 4. Middleware pipeline theo thứ tự (`Program.cs`)

1. Kestrel ẩn `Server` header (`:20`).
2. `Database.Migrate()` + `PRAGMA journal_mode/busy_timeout/synchronous` + `SeedDataAsync` chạy **mỗi lần startup** (`:332-345`, `:541-658`).
3. `UseExceptionHandler`: nhánh JSON/AJAX trả JSON 500 + traceId (`:349-371`); nhánh còn lại re-execute `/Home/Error` (`:373-375`).
4. HSTS (non-Dev) hoặc Swagger (Dev) (`:377-385`).
5. `UseForwardedHeaders` (`:387`), cấu hình clear `KnownNetworks/KnownProxies` (`:51-56`) → tin mọi proxy.
6. `UseHttpsRedirection` (`:388`).
7. Chặn static `/sent-emails` bằng path-normalization (`:392-407`).
8. `UseResponseCompression`, `UseResponseCaching` (`:408-409`).
9. `UseRequestLocalization` cố định `vi-VN` (`:412-418`).
10. Security headers + CSP (có `'unsafe-inline'` cho script/style, form-action gồm MoMo/Google/Facebook) (`:422-456`).
11. `UseStaticFiles` (cache policy theo path/`?v=`; `/user-uploads/` public 1h) (`:460-489`).
12. `UseStatusCodePagesWithReExecute("/Home/Error")` cho non-API/non-hub/non-AJAX (`:493-498`).
13. `UseRouting` (`:500`) → `UseRateLimiter` (`:501`) → `UseAuthentication` (`:503`).
14. Stealth 404 cho `/Admin*`, `/hubs/admin`, `/Products/Create|Edit|Delete|DeleteGalleryImage`, `/Orders/Index` khi thiếu role (`:507-520`, logic `SecurityGuards.cs:24-54`).
15. `UseAuthorization` (`:522`), `UseSession` (`:523`).
16. Endpoints: `MapHealthChecks("/health")`, `MapControllerRoute(areas)`, `MapControllerRoute(default)`, `MapHub<AdminHub>("/hubs/admin")`, `MapHub<ChatHub>("/hubs/chat")` (`:525-536`).

Quan sát: `UseSession` sau Auth/Authz nhưng trước endpoint nên controller đọc được session **[Verified]**; predicate phân loại JSON/AJAX bị lặp giữa `SecurityGuards.IsJsonOrAjaxRequest` (`SecurityGuards.cs:12-16`) và inline check `Program.cs:494-497` **[Verified]**.

## 5. Entry points, stores & services

- **MVC Customer:** `Account`, `Addresses`, `Cart`, `Chat`, `Checkout`, `Compare`, `Home`, `Orders`, `PaymentSimulator`, `Products`, `Returns`, `Suggest`, `Wishlist` (`Web/Controllers/*`) **[Verified]**. `ProductsController` chứa cả action admin CRUD (`ProductsController.cs:172-690`), trong khi listing admin nằm ở `Areas/Admin/Controllers/ProductsController.cs` → admin product surface **split-brain** giữa 2 controller/2 routing area.
- **MVC Admin (`Areas/Admin`):** `AuditLogs`, `Banners`, `Categories`, `Chat`, `Coupons`, `Dashboard`, `Inventory`, `Orders`, `Products`, `Reports`, `Returns`, `Reviews`, `Subscribers`, `Users` **[Verified]**.
- **REST API:** `/api/auth/token` (`AuthApiController`), `/api/products`, `/api/products/{id}`, `/api/products/suggest` (`ProductsApiController`), `/api/suggest` (`SuggestController` — MVC controller, không `[ApiController]`), `/api/orders`, `/api/orders/{id}` (`OrdersApiController`, `[Authorize(AuthenticationSchemes="Bearer")]`), `/api/locations/*` (`LocationsApiController`) **[Verified]**.
- **SignalR:** `ChatHub` (`[Authorize]` dòng 11, room `"room:{userId}"`, group `"Staff"`; dùng `AppDbContext` trực tiếp — `ChatHub.cs:11-16`), `AdminHub` (`[Authorize(Roles="Admin,Manager")]` dòng 10, group `"Admins"` — `AdminHub.cs:10-24`) **[Verified]**.
- **Startup/background:** chỉ có seeding đồng bộ trong `Program.cs`; **không** có background job nào (không timeout đơn, không retry email/SignalR/outbox) **[Verified]**.
- **Stores:** SQLite (`AppDbContext`, 21 `DbSet` + Identity — `AppDbContext.cs:11-31`); Session (`ShoppingCart`, `CouponCode/CouponDiscount/CouponMaxDiscount` keys — `CartController.cs:46-48`, `CheckoutController.cs:903-905`); `IMemoryCache`; filesystem `wwwroot/user-uploads` + `wwwroot/sent-emails`; external MoMo HTTP, SMTP, VietQR image URL (`VietQrOptions`) **[Verified]**.

## 6. End-to-end data flow

```mermaid
sequenceDiagram
  autonumber
  actor KH as Khách (Identity cookie)
  participant MW as Middleware (Program.cs)
  participant CTL as MVC Controllers
  participant CART as DbCartService
  participant DB as AppDbContext / SQLite
  participant STK as StockService
  participant PAY as MoMo / VietQR / Simulator
  participant HUB as SignalR AdminHub
  KH->>MW: GET /Products, POST /Cart/Add (AntiForgery)
  MW->>CTL: Auth + RateLimiter + Stealth guard
  CTL->>CART: AddItem (guest: Session JSON; logged-in: UserCarts DB)
  KH->>MW: POST /Checkout/PlaceOrder (ValidateAntiForgeryToken, checkout rate limit)
  CTL->>CART: GetCart (session/DB)
  CTL->>DB: PriceCartAsync — tính lại giá từ Product/Variant
  CTL->>DB: BeginTransaction → STK.DeductForSaleAsync + coupon TimesUsed + Order/OrderItems/StockLog (không ghi OrderLog)
  CTL->>DB: Commit; PointsEarned lưu trên Order (chỉ cộng điểm khi Delivered)
  alt MoMo
    CTL->>PAY: CreatePaymentAsync (ký HMAC)
    PAY-->>CTL: MoMoReturn / MoMoIpn (verify signature + amount)
    CTL->>DB: ConfirmMoMoOrderIfPendingAsync
  else Chuyển khoản / VietQR
    CTL->>DB: Order Pending + OrderLog xác nhận chuyển khoản
    CTL->>HUB: NewOrder + ChatNotify
  else COD
    CTL->>DB: Order Pending
  end
  CTL->>HUB: NotifyNewOrderAsync
  CTL->>PAY: SendOrderConfirmationEmail (SmtpEmailSender → LocalFile fallback)
  KH->>MW: GET /Checkout/PaymentStatus (poll DB / query MoMo)
  KH->>MW: POST /Admin/Orders/UpdateStatus (Admin/Manager)
  MW->>CTL: Admin orders → StockService.ReturnOnCancelAsync / AuditLogger / AdminHub
  KH->>MW: ReturnRequest approve → StockService.ReturnItemsAsync (restock + StockLog)
```

## 7. Architecture deviations & drift (verified)

### ARCH-D1 — Web bypass Repository, dùng `AppDbContext` trực tiếp ở 26/33 controller/hub
- **Nhãn:** [Verified] — **Dimension:** architecture/SSOT.
- **Evidence:** `Program.cs:185-187` đăng ký `IProductRepository`, `IOrderRepository`, nhưng 26/33 file trong `Controllers/`, `Areas/Admin/Controllers/`, `Hubs/` reference `AppDbContext`; ví dụ số lần gọi `_db.`: `Controllers/ProductsController.cs` 34, `Controllers/CheckoutController.cs` 32, `Areas/Admin/Controllers/OrdersController.cs` 22, `Controllers/CartController.cs` 17, `Controllers/AddressesController.cs` 17, `Controllers/WishlistController.cs` 14, `Controllers/AccountController.cs` 12, `Controllers/HomeController.cs` 12, `Areas/Admin/Controllers/InventoryController.cs` 12, `Areas/Admin/Controllers/BannersController.cs` 11, `Areas/Admin/Controllers/ReturnsController.cs` 11; hub `Hubs/ChatHub.cs:14-16`; `Controllers/Api/ProductsApiController.cs:17`; `Controllers/Api/OrdersApiController.cs:18`.
- **Expected vs Actual:** Clean Architecture kỳ vọng Web chỉ gọi abstraction (repository/application service); thực tế Web chứa EF query + transaction + `ExecuteUpdateAsync` + tracking.
- **Impact:** thay đổi persistence/provider hoặc thêm test tích hợp phải sửa nhiều controller; repository (`Repository<T>` chỉ có CRUD cơ bản — `Repository.cs:21-31`) gần như chỉ được dùng cho vài query.
- **Gợi ý:** gom query/transaction vào application service (Infrastructure hoặc project Application), giữ controller mỏng; ưu tiên `CheckoutController`, `Admin/OrdersController`, `StockService`.

### ARCH-D2 — Business logic nằm trong Controller/Service của Web và cả Razor View
- **Nhãn:** [Verified] — **Dimension:** architecture/SSOT + contract drift.
- **Evidence:**
  - `CheckoutController.cs` 1285 dòng: inject 14 dependency (`:29-58`), tự chạy transaction trừ kho + coupon + tạo order + điểm (`:239-331`); `BuildCheckoutSummary` trả `object` anonymous (`:897-924`) rồi `SummaryJson` cast `(dynamic)baseSummary).grandTotal` (`:937`) → mất type-safety cross-layer.
  - `StockService.cs:56-129` (nghiệp vụ kho trong Web), `SemanticSuggestService.cs` (TF-IDF trong Web), `DbCartService.cs:96-170` (merge session→DB).
  - View tính toán nghiệp vụ: `Views/Cart/Index.cshtml:8-11` gọi `OrderMath` để tính tổng; `Views/Orders/Details.cshtml:9` tự tính `couponDiscount = Model.Total * Model.CouponDiscountPercent / 100` (bỏ qua `MaxDiscountAmount` và khác `OrderMath.EffectiveCouponDiscount`); `Areas/Admin/Views/Orders/PrintInvoice.cshtml:7-9` hardcode VAT 10% và tính thuế trong view.
  - Hai đường tính tiền: summary/`CartController.BuildCartSummary` (`CartController.cs:78-113`) dùng `UnitPrice` lưu trong Session/`CartItem.Subtotal`, còn `PlaceOrder` re-price từ DB (`CheckoutController.cs:186-210`) → có thể lệch tạm tính và đơn thực tế khi giá/khuyến mãi đổi giữa chừng.
- **Impact:** single source of truth cho pricing/order math bị phân mảnh; test chỉ bao được từng mảnh; UI có thể hiển thị số khác đơn đã lưu.
- **Gợi ý:** đưa toàn bộ tính toán vào `Core/Pricing` + một `CheckoutService`; view/JS chỉ render dữ liệu server đã tính; xóa công thức trùng trong view.

### ARCH-D3 — Infrastructure phụ thuộc hosting ASP.NET Core; Core phụ thuộc Identity package
- **Nhãn:** [Verified] — **Dimension:** architecture/SSOT.
- **Evidence:** `TaiNgheVN.Infrastructure.csproj` có `<FrameworkReference Include="Microsoft.AspNetCore.App" />`; `LocalFileEmailSender.cs:16` và `LocalFileStorageService.cs:20` nhận `IWebHostEnvironment`; `TaiNgheVN.Core.csproj` ref `Microsoft.Extensions.Identity.Stores`; `AppUser.cs:6` kế thừa `IdentityUser`.
- **Impact:** adapter (email/file) không tái sử dụng được ngoài ASP.NET host; Core không “không phụ thuộc” như tài liệu mô tả. Mức độ: thấp–trung bình, không gây lỗi runtime trực tiếp.

### ARCH-D4 — Startup migration + seeding + PRAGMA trong `Program.cs`
- **Nhãn:** [Verified] — **Dimension:** edge cases/data integrity.
- **Evidence:** `Program.cs:333-345` gọi `Database.Migrate()` + `ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;")` trên **một** connection lúc startup; cấu hình runtime chỉ là `UseSqlite(connectionString, ...)` (`:37-38`), không có connection interceptor. `SeedDataAsync` (`:541-658`) chạy ở mọi môi trường: tạo roles, migrate role `"User"`→`"Customer"`, seed admin (dev password hardcoded `Admin@123` `:577`; non-dev cần `Seed:AdminPassword`), migrate `AppUser.Address`→`UserAddresses` (ghi DB mỗi startup, `:629-644`); dev-only: catalog mở rộng, ảnh, admin logs, `DemoDataSeeder` (`:646-657`); `SeedExtendedCatalogAsync` tạo/sửa product & variant (`:956-1028`).
- **Actual:** `journal_mode=WAL` bền theo file DB, nhưng `busy_timeout`/`synchronous` chỉ áp cho connection startup — các connection pool runtime không được áp **[Verified về code; mức ảnh hưởng runtime SQLITE_BUSY [Unverified/Assumed]]**.
- **Impact:** startup chậm/phụ thuộc DB writable; seeding là code nghiệp vụ trộn trong entrypoint; nguy cơ ghi đè/lệch dữ liệu khi seed chạy lại (chỉ dev).

### ARCH-D5 — SSOT constants & duplicated rules
- **Nhãn:** [Verified] — **Dimension:** business logic consistency + contract drift.
- **Evidence:**
  - **Store info:** cấu hình `Store` trong `appsettings.json` (`StoreOptions`), nhưng hotline/email hardcode rải rác: `Views/Cart/Index.cshtml:213`, `Views/Checkout/Index.cshtml:238`, `Views/Home/Faq.cshtml:10,39-40`, `Privacy.cshtml:46-47`, `ReturnPolicy.cshtml:33,54`, `ShippingPolicy.cshtml:62`, `Views/Products/Details.cshtml:353`, và cả `Areas/Admin/Views/Orders/PrintInvoice.cshtml:162` (dù view đã inject `StoreOpts` ở `:3`).
  - **Free-ship threshold:** `MembershipHelper` (`MembershipLevel.cs:27-29,55-59`) là nguồn chuẩn; `CartController.cs:32-44` tính threshold theo hạng thành viên và truyền `ViewBag.FreeShippingThreshold`, nhưng `Views/Cart/Index.cshtml:213` vẫn hardcode “Miễn phí giao hàng từ 500.000₫”. `LocationsApiController.cs:46-58` luôn trả `freeShippingThreshold = ShippingFeeCalculator.FreeShippingThreshold` (Bronze), bỏ qua hạng thành viên → contract API `/api/locations/shipping-fee` khác checkout.
  - **Low-stock threshold:** `StockService.cs:10,16,21` định nghĩa `LowStockThreshold = 5`, `IsLowStock => stock < 5`, `GetLowStockAsync` dùng `p.Stock < t` (loại stock=5); nhưng `Areas/Admin/Controllers/ProductsController.cs:43` filter `"low"` dùng `p.Stock > 0 && p.Stock <= 5` (gồm stock=5) → off-by-one giữa 2 màn admin.
  - **Suggest/search endpoints trùng:** `ProductsController.SearchSuggest` cache key `suggest:{keyword}:{limit}` 2 phút (`:531-562`), `SemanticSuggestService` cache `suggest:{normalized}` 10 phút (`:21-22,59`), `SuggestController` `/api/suggest`, `ProductsApiController` `/api/products/suggest` — cùng dữ liệu nhưng shape JSON/giá/cache khác nhau.
  - **Auth policy lặp:** `SecurityGuards.cs:24-54` hardcode danh sách route (`/Admin`, `/hubs/admin`, `/Products/Create|Edit|Delete`, `/Orders/Index`) + role Admin/Manager, song song với `[Authorize(Roles=…)]` trên controller; đổi route/role phải sửa 2 nơi.
  - **Demo seed vs runtime:** `DemoDataSeeder.cs:363-373` tính giảm thành viên/coupon bằng `subtotal * pct / 100` (không cap như `OrderMath.MembershipDiscountAmount/CouponDiscountAmount`), `PointsEarned = grandTotal/10_000` trên `grandTotal = subtotal − membershipAmount − couponAmount` (không gồm ship) — lệch chủ yếu do thiếu cap giảm giá làm `goodsTotal`/điểm khác `CheckoutController.cs:239-253` (`OrderMath.GrandTotal` + `goodsTotal / 10_000`) → dữ liệu demo lệch công thức thật.
- **Impact:** sửa policy/threshold phải sửa nhiều nơi; UI/API/DB lệch nhau.

### ARCH-D6 — Cache không có invalidation (state sync)
- **Nhãn:** [Verified] — **Dimension:** architecture/SSOT + edge cases.
- **Evidence:** `HomeController.cs:18,32-66` cache `home:index:v1` 5 phút (`IMemoryCache`); `SemanticSuggestService.cs:21-22,59` cache 10 phút; `ProductsController.cs:538-561` cache 2 phút. Grep toàn repo **không có** `_cache.Remove`/invalidation nào khi admin CRUD product/banner/category/coupon (`Areas/Admin/Controllers/*`).
- **Failure scenario:** admin đổi giá/stock/banner hoặc sale hết hạn (`SaleEndDate`), trang chủ/suggest vẫn trả dữ liệu cũ tới 5–10 phút; cache key `v1` cố định, không phân biệt theo user/role (hiện dữ liệu home không cá nhân hóa nên không rò rỉ chéo user **[Verified]**).
- **Gợi ý:** tập trung cache vào 1 service có điểm invalidate sau khi ghi (hoặc dùng version token tăng khi mutation).

### ARCH-D7 — Dead code / legacy path / artifact bị serve public
- **Nhãn:** [Verified] (no in-repo caller) — **Dimension:** architecture/SSOT.
- **Evidence:**
  - `SessionCartService.cs` không được đăng ký/không được dùng; `Program.cs:227` map `ICartService → DbCartService`. Tài liệu `PROJECT_CONTEXT.md:874` vẫn ghi `ICartService → SessionCartService` → doc drift.
  - `IPaymentGateway → MockPaymentService` đăng ký vô điều kiện (`Program.cs:193`), luôn success sau 1s (`MockPaymentService.cs:13-23`); chỉ được dùng trong `CheckoutController.CreatePayment` (`:953-971`) — `PaymentWebhook` (`:991-1013`) không dùng `IPaymentGateway`, chỉ kiểm tra `Payment:WebhookSecret` rồi trả `{success:true}`; không có view/JS nào trong repo gọi 2 endpoint này **[Verified no caller]**; comment ghi route `api/payment/create|status|webhook` nhưng route thực là MVC `/Checkout/CreatePayment|PaymentStatus|PaymentWebhook` (comment drift `CheckoutController.cs:952,973,991`). Caller ngoài repo: **[Unverified/Assumed]**.
  - `PaymentSimulatorController` (`[Authorize]`, `:14-46`) + view `Views/PaymentSimulator/BankGateway.cshtml` (auto redirect `PaymentCallback` sau 3s) được map ở mọi môi trường; là fallback khi `VietQrOptions` chưa cấu hình (`CheckoutController.cs:558,1177-1179`).
  - `wwwroot/design-mocks/*` và `wwwroot/design-samples/*` (HTML/PNG) được `UseStaticFiles` serve public (`Program.cs:460-489`) và không được tham chiếu trong code (grep 0 hit).
  - `HomeController` inject `IConfiguration` chỉ dùng cho sitemap (`HomeController.cs:114-115`).

### ARCH-D8 — Router/middleware & production surface: các điểm cần đồng bộ
- **Nhãn:** [Verified] — **Dimension:** authorization/security bypass (chi tiết thuộc auth-sec) + architecture.
- **Evidence:**
  - `UseForwardedHeaders` clear `KnownNetworks/KnownProxies` (`Program.cs:51-56`) → chấp nhận `X-Forwarded-*` từ mọi nguồn; ảnh hưởng IP rate limiter (`ClientIp` đọc `Connection.RemoteIpAddress`, `:74-75`) nếu không có proxy tin cậy.
  - CSP cho phép `'unsafe-inline'` script/style (`:441-443`) do views dùng inline script.
  - Stealth 404 middleware (`:507-520`) chạy trước `UseAuthorization`; đây là lớp bảo vệ phụ nhưng dựa trên string path (`SecurityGuards.cs:24-54`) → dễ lọt route mới (ví dụ chỉ dựa `[Authorize]` thì vẫn an toàn về authz, nhưng lộ 403/redirect khác hành vi stealth).
  - `UseSession` đặt sau `UseAuthentication/UseAuthorization` (`:503-523`) — hợp lệ hiện tại vì session chỉ dùng trong controller, nhưng middleware chèn sau này không thể đọc session.

### ARCH-D9 — SQLite path tương đối & nhiều DB file trong repo
- **Nhãn:** [Verified files]; hành vi tùy lệnh chạy **[Unverified/Assumed]** — **Dimension:** architecture/SSOT + data integrity.
- **Evidence:** `appsettings.json` dùng `ConnectionStrings:DefaultConnection = "Data Source=TaiNgheVN.db"` (tương đối theo CWD); repo đồng thời có `TaiNgheVN.db` (root) và `TaiNgheVN.Web/TaiNgheVN.db` (cùng `TaiNgheVN.Web/TaiNgheVN.db.e2e-backup`). Docker ghi đè bằng absolute `Data Source=/app/data/TaiNgheVN.db` (`Dockerfile`) và volume `/app/data`.
- **Impact:** chạy từ root khác chạy trong project dir có thể dùng 2 DB khác nhau; các file `.db*` trong repo dễ bị commit/seed nhầm. Gợi ý: chuẩn hóa path tuyệt đối theo `ContentRootPath` hoặc env, không để file DB trong source tree.

### ARCH-D10 — Không có background/outbox; notification nằm trong request
- **Nhãn:** [Verified] — **Dimension:** edge cases/data integrity.
- **Evidence:** không có `IHostedService`/`BackgroundService`/Hangfire/Quartz trong repo; `CheckoutController.NotifyAdminNewOrderAsync` (`:823-844`), `SendOrderConfirmationEmailAsync` (`:846-880`) chạy inline, lỗi chỉ log warning; điểm thành viên cộng khi Delivered là comment/chờ flow admin (không có job đối soát).
- **Impact:** request checkout kéo theo I/O SMTP/SignalR; lỗi gửi mail/thông báo mất vĩnh viễn (không retry); không có cơ chế tự hủy đơn treo/chờ thanh toán.

### ARCH-D11 — Hai bề mặt Admin cho Products & cấu trúc service lệch tài liệu
- **Nhãn:** [Verified] — **Dimension:** architecture/SSOT.
- **Evidence:** `Controllers/ProductsController.cs` chứa `Create/Edit/Delete/DeleteGalleryImage` (`:172-690`, `[Authorize(Roles="Admin,Manager")]`, view `Views/Products/*`, redirect về `Admin/Products/Index` tại `:524`), còn listing admin ở `Areas/Admin/Controllers/ProductsController.cs:10-67` (cũng tự query `AppDbContext`, filter low-stock `<=5`). Trong khi đó phần lớn admin dùng area route.
- **Impact:** dễ sửa 1 nhánh bỏ nhánh kia (validation, filter, audit, authorization), khó phân quyền/route test.

## 8. Điểm đã kiểm tra và nhất quán

- **Chiều phụ thuộc project:** Core không ref Infrastructure/Web; Infrastructure chỉ ref Core; Web ref cả hai (`*.csproj`) **[Verified]**.
- **API JWT tách khỏi cookie:** `/api/orders` khai báo `[Authorize(AuthenticationSchemes="Bearer")]` (`OrdersApiController.cs:12`); JWT validation có issuer/audience/lifetime/signing key, key <32 ký tự bị từ chối (`Program.cs:239-267`, `JwtService.cs:17-40`) **[Verified]**.
- **SignalR được bảo vệ:** `ChatHub` `[Authorize]` + kiểm tra room ownership (`ChatHub.cs:11-16,53,88`); `AdminHub` `[Authorize(Roles="Admin,Manager")]` (`AdminHub.cs:10`) **[Verified]**.
- **Attribute routing & area routing:** API controllers có `[Route("api/...")]`; `MapControllerRoute` cho area/default và `MapHub` được map (`Program.cs:527-536`) **[Verified]**.
- **Anti-forgery cho POST trạng thái:** `PlaceOrder/PlaceOrderJson/PayWithMoMo/ConfirmBankTransferNotice` đều `[ValidateAntiForgeryToken]`; `MoMoIpn/PaymentWebhook/PaymentCallback` là callback ngoài nên `[AllowAnonymous]`/`[IgnoreAntiforgeryToken]` — hành vi có chủ đích; đánh giá xác thực chữ ký thuộc payment/auth-sec **[Verified]**.
- **Rate limiting gắn đúng nhóm:** policy `auth` trên `AuthApiController` + các action Account login/register/reset (`AccountController.cs:69,118,251,752,789`); `checkout` trên 4 action Checkout (`:343,690,1024,1234`) **[Verified]**.
- **Query splitting** bật `SplitQuery` toàn cục (`Program.cs:38`) **[Verified]**.
- **Upload guard:** `LocalFileStorageService.cs:14-16,30-35` giới hạn 5MB, extension jpg/jpeg/png/gif/webp **[Verified]**.
- **Seeding dev-only cho demo:** `DemoDataSeeder` chỉ gọi khi `env.IsDevelopment()` (`Program.cs:653-657`); `SeedExtendedCatalogAsync` chỉ chạy Dev hoặc `Seed:EnableCatalogSeed=true` (`:622-627`) **[Verified]**.
- **Health check:** `/health` + `DatabaseHealthCheck` (`Program.cs:59-60,525,1069-1088`) **[Verified]**.

## 9. Đối chiếu tài liệu (giả thuyết → bằng chứng)

| Claim (README/PROJECT_OVERVIEW/PROJECT_CONTEXT) | Kết luận | Evidence |
| :--- | :--- | :--- |
| “Clean Architecture 3 layers + Tests”, Core thuần domain | **Đúng một phần ở csproj, lệch ở thực tế** [Verified] | `csproj` đúng hướng, nhưng 26/33 controller/hub dùng `AppDbContext` trực tiếp; business logic ở `Web/Services/*` + controller; Infra ref `Microsoft.AspNetCore.App` |
| “Web phụ thuộc Core + Infrastructure” | Đúng [Verified] | `TaiNgheVN.Web.csproj` |
| “190 unit & integration tests” | Chưa xác minh số thực chạy; repo có 11 file test / 97 `[Fact]/[Theory]` [Verified attributes]; tổng test runtime [Unverified/Assumed] | `TaiNgheVN.Tests/*` |
| “Tự động migrate + seed dữ liệu mẫu khi khởi động” | Đúng; demo data chỉ ở Development [Verified] | `Program.cs:332-345,541-658` |
| `PROJECT_CONTEXT.md:874`: DI map `ICartService → SessionCartService` | **Sai so với code** [Verified] | `Program.cs:227` map `ICartService → DbCartService`; `SessionCartService` không được dùng |
| `PROJECT_OVERVIEW.md:413`: `SessionCartService` unused | Đúng [Verified] | Không có registration/caller |
| Đồng bộ giỏ Session → DB khi đăng nhập | Có [Verified] | `DbCartService.cs:96` `MergeSessionCartIntoDb`; gọi tại `AccountController.cs:84,158,232,297,696,713` |
| Sinh viên/khách xem giá & phí ship theo hạng thành viên | Lệch ở một số bề mặt [Verified] | `/api/locations/shipping-fee` luôn dùng threshold Bronze (`LocationsApiController.cs:46-58`); Cart view hardcode 500.000₫ (`Views/Cart/Index.cshtml:213`) |

## 10. Liên kết

- Dashboard: [[00-Audit-Dashboard]]
