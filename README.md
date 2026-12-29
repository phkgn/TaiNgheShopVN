# TaiNgheVN — E-Commerce Platform chuyên Tai Nghe Chính Hãng

Website thương mại điện tử bán lẻ tai nghe chính hãng xây dựng bằng **ASP.NET Core 8 MVC + Blazor Server**, kiến trúc **Clean Architecture (3 layers + Tests)**, hỗ trợ **Dual-DB (SQLite & MS SQL Server)** qua **Entity Framework Core 8**, **ASP.NET Identity**, **SignalR (`AdminHub`)**, **REST API (JWT + Swagger)** và **Agentic RAG Chatbot (DeepSeek + Ollama `bge-m3` + Qdrant)**.

- **Địa chỉ cửa hàng mặc định:** `31 Trịnh Đình Thảo, Quận Tân Phú, TP. Hồ Chí Minh` (cấu hình tập trung qua mục `Store` trong `appsettings.json`).
- **URL mặc định (Development):** `http://localhost:5037` (hoặc `http://127.0.0.1:5199` khi chạy qua `scripts/start-dev-ai.ps1`)

---

## Kiến trúc dự án

```text
TaiNgheVN.sln
├── TaiNgheVN.Core/            # Domain layer: Entities (incl. AiChatMessage, VectorSyncOutbox, EmailOutboxMessage), Interfaces, Models, Pricing (OrderMath, CartPricing, ShippingFeeCalculator, ReturnRefundCalculator), OrderStateMachine, Security/HtmlSanitizer, Validation/VnPhone
├── TaiNgheVN.Infrastructure/  # Data & Adapters: AppDbContext (SQLite) + SqlServerAppDbContext (MS SQL Server), EF Migrations (SQLite & SqlServer), ExtendedCatalogSeed, Repositories, SmtpEmailSender, LocalFileEmailSender, LocalFileStorageService
├── TaiNgheVN.Web/             # Presentation, Blazor & API: MVC Controllers, Areas/Admin, Components (Blazor), Controllers/Api, Data (AppDataSeeder, DemoDataSeeder), Hubs (AdminHub), Services/Ai (AgenticRagOrchestrator, AiToolRegistry 17 tools, HybridProductRetrievalService, PolicyRetrievalService, VectorSyncBackgroundService, DeepSeekClient, OllamaEmbeddingService, QdrantVectorStore), Services/Checkout, Services/BackgroundEmailQueue (persistent EmailOutbox), wwwroot
└── TaiNgheVN.Tests/           # xUnit automated test suite (1,555+ tests: unit, integration, Agentic RAG harness, SQL Server migration smoke tests)
```

---

## Tính năng chính đã triển khai

### 1. Khách hàng & Mua sắm
- **Danh mục & Sản phẩm:** Sản phẩm có biến thể (`ProductVariant` theo màu/tùy chọn), bắt buộc chọn biến thể khi thêm vào giỏ, badge biến thể rõ ràng (`_VariantBadge`) xuyên suốt giỏ hàng/thanh toán/đơn hàng/hóa đơn/đổi trả, xem nhanh 50/50 căn giữa (`_QuickView`), gallery ảnh, thông số kỹ thuật (`TechSpecsJson`), Flash Sale (`SaleEndDate`), gợi ý sản phẩm liên quan bằng **Content-Based Filtering (TF-IDF + Cosine Similarity)** và phân trang thống nhất (`_Pagination.cshtml`).
- **Tìm kiếm & So sánh:** Tìm kiếm gợi ý thông minh ngoại tuyến (`ProductSuggestionService`: TF-IDF có trọng số + chuẩn hóa tiếng Việt + nhận diện khoảng giá) và gợi ý sản phẩm liên quan (Content-Based Filtering: TF-IDF + Cosine Similarity), lọc/sắp xếp/phân trang, so sánh sản phẩm, Wishlist, đánh giá có kiểm duyệt.
- **Giỏ hàng & Sổ địa chỉ:** Đồng bộ giỏ hàng Session → DB khi đăng nhập, cập nhật giá và tạm tính trực tiếp khi đổi biến thể/số lượng trong giỏ, sổ địa chỉ nhiều bản ghi, dropdown **63 Tỉnh/Thành → Quận/Huyện → Phường/Xã** (`/api/locations/*`).
- **Phí vận chuyển theo vùng (xuất phát từ kho 31 Trịnh Đình Thảo, Q. Tân Phú):**
  - Lân cận kho Tân Phú (Tân Phú, Tân Bình, Bình Tân, Q.6, Q.10, Q.11, Q.12): `15.000₫` (`2–4 giờ`)
  - Nội thành TP.HCM (`1 ngày`) & Nội thành Hà Nội (`1–2 ngày`): `20.000₫`
  - Ngoại thành TP.HCM (`1–2 ngày`) & Đô thị / vùng lân cận (`2–3 ngày`): `25.000₫`
  - Liên tỉnh tiêu chuẩn: `30.000₫` (`3–4 ngày`) · Vùng xa / Miền núi / Hải đảo: `35.000₫` (`4–5 ngày`)
  - Lưu snapshot `ShippingFee` trực tiếp vào `Order` và cộng vào tổng thanh toán (tích điểm & hoàn trả tự động tách riêng phí ship).
- **Chương trình thành viên (`1 điểm / 10.000₫`):**
  - **Đồng** (`0 – 1.999 điểm`): `0%` · Freeship từ `500.000₫`
  - **Bạc** (`2.000 – 9.999 điểm`): `-3%` (tối đa `250.000₫`/đơn) · Freeship từ `300.000₫`
  - **Vàng** (`≥ 10.000 điểm`): `-5%` (tối đa `500.000₫`/đơn) · **Freeship mọi đơn (`0₫`)** + ưu tiên bảo hành
- **Mã giảm giá (Coupon):** Hỗ trợ điều kiện đơn tối thiểu (`MinOrderAmount`), giới hạn lượt dùng, hạn sử dụng, và **trần giảm tối đa (`MaxDiscountAmount`, VD giảm 10% tối đa 60.000₫)**. Các mã không tồn tại, bị vô hiệu hóa, hết hạn hoặc hết lượt trả cùng thông báo thống nhất (`"Mã giảm giá không tồn tại hoặc đã hết hạn."`) để không lộ trạng thái vô hiệu hóa.
- **Thanh toán & Vòng đời đơn hàng:**
  - **COD** (Thanh toán khi nhận hàng — luôn khả dụng).
  - **Chuyển khoản ngân hàng (VietQR `img.vietqr.io`):** Sinh mã QR chuẩn Napas247 điền sẵn STK, số tiền và nội dung `TAINGHEVN {OrderId}`; nút báo đã chuyển khoản gửi thông báo realtime sang Admin. **Production/Staging bắt buộc cấu hình** `VietQR:AccountNo` & `VietQR:AccountName` (thiếu sẽ từ chối `BankTransfer` trước khi tạo đơn, **không** fallback `PaymentSimulator`); chỉ **Development** mới cho phép fallback `PaymentSimulator`. (MoMo đã ngừng hỗ trợ cho đơn mới.)
  - **Tự động hủy đơn quá hạn:** Background worker `PendingOrderExpiryHostedService` tự động hủy các đơn `BankTransfer` đang `Pending` quá hạn `Payment:PendingExpiryMinutes` (mặc định `20` phút), hoàn kho và trả lượt coupon.
  - **Gửi email xác nhận bền vững:** Email xác nhận đơn hàng qua Gmail SMTP được lưu vào bảng `EmailOutbox` và xử lý nền bởi `BackgroundEmailQueue` với cơ chế retry có giới hạn và trạng thái `DeadLetter` (không mất email khi restart hoặc lỗi mạng tạm thời).

### 1b. Trợ lý AI — Agentic RAG Chatbot
- **Kiến trúc Hybrid Local RAG + Cloud LLM:** Embedding tiếng Việt/đa ngôn ngữ chạy cục bộ bằng **Ollama (`bge-m3`, 1024 chiều)**, Vector DB chạy cục bộ bằng **Qdrant (`localhost:6333`)**, suy luận & gọi tool bằng **DeepSeek API** (hỗ trợ SSE streaming từng token qua `POST /api/ai-chat/messages/stream`).
- **17 công cụ chỉ đọc (Read-only) phân quyền 3 cấp (RBAC theo DB `Admin > Manager > Customer`):**
  - **Customer (8 tools):** tìm kiếm ngữ nghĩa + lọc catalog, xem chi tiết/so sánh sản phẩm, tra cứu chính sách shop, xem giỏ hàng, đơn hàng/đổi trả, hạng thành viên & mã giảm giá của chính mình.
  - **Manager (12 tools):** kế thừa Customer + danh sách đơn cần xử lý toàn shop, cảnh báo tồn kho thấp, đổi trả & đánh giá chờ duyệt, phiếu nhập kho (`PurchaseOrders`).
  - **Admin (17 tools):** kế thừa Manager + thống kê doanh thu thuần (theo khoảng ngày hoặc `allTime=true`), nhật ký kiểm toán/tồn kho, trạng thái hệ thống AI, phân tích khách hàng ẩn danh (0 PII), hiệu quả mã giảm giá & khuyến mãi.
- **Đồng bộ bền vững & Tự động fallback:** Mọi thao tác sửa sản phẩm/danh mục ghi `VectorSyncOutbox` trong cùng transaction SQL; khi Qdrant hoặc Ollama tắt, chatbot tự động chuyển sang truy vấn SQL/SSOT.
- **Bảo mật & UI:** Bắt buộc đăng nhập, kiểm tra CSRF, phân vùng lịch sử theo `(UserId, EffectiveRole)`, ẩn PII trên cả đầu vào lẫn dữ liệu tool, giao diện widget mở rộng (`_AiChatWidget.cshtml` + `ai-chat.js` 0% `innerHTML`), tự ẩn khi in (`@media print`).

### 2. Tài khoản & Bảo mật
- ASP.NET Identity, **2FA Authenticator (TOTP)** + recovery codes, kiểm tra `SecurityStamp` mỗi `30` giây để thu hồi session nhanh khi bị khóa hoặc hạ quyền, và stealth `404` khi truy cập trái phép.
- **Đăng nhập bằng Google OAuth & Facebook OAuth** (tự động ẩn nút nếu chưa cấu hình credentials, tự tạo tài khoản & gộp giỏ hàng).
- **Gửi email thật qua Gmail SMTP** (`SmtpEmailSender`) cho Quên mật khẩu, Xác thực email và Xác nhận đơn hàng. Chỉ **Development/Testing** mới fallback về `LocalFileEmailSender` ghi HTML vào `wwwroot/sent-emails/` khi thiếu credentials (HTTP bị chặn 404); **Production/Staging bắt buộc cấu hình SMTP** và fail-fast khi khởi động nếu thiếu — không ghi token/PII ra file.
- Rate Limiting (`global`, `auth`, `checkout`) partition theo client IP thật (chỉ tin `X-Forwarded-For` từ reverse proxy được cấu hình tường minh; mặc định tắt cho Kestrel trực tiếp), Security Headers (CSP nghiêm ngặt không dùng `unsafe-inline` với nonce theo từng request, `X-Frame-Options`, `X-Content-Type-Options`, ẩn header `Server: Kestrel`), `HtmlSanitizer`, chống Open Redirect & XSS.

### 3. Quản trị (Admin) & API
- **Admin Dashboard:** Thống kê doanh thu/đơn hàng/tồn kho, biểu đồ Chart.js, cảnh báo realtime qua SignalR (`AdminHub`).
- **Quản lý nghiệp vụ:**
  - Sản phẩm: **Import/Export hàng loạt theo SKU (CSV/XLSX)** kèm bước xem trước (`ImportPreview`, kiểm tra fingerprint tránh ghi đè dữ liệu cũ) và upload **ZIP ảnh / nhiều file ảnh** (`ProductImportService`), **tạo ma trận biến thể (variant matrix generator)** khi chỉnh sửa sản phẩm. Phân quyền chặt chẽ: `Manager` chỉ được tạo biến thể mới với `Stock = 0`; mọi thao tác thay đổi tồn kho phải qua `Admin` (Kho / Phiếu nhập).
  - Danh mục, Banner, Đơn hàng + **In hóa đơn A4 (`PrintInvoice`)** (kèm dòng VAT đã bao gồm theo `Store:VatRatePercent`), Tồn kho & Phiếu nhập (`StockLog`, `PurchaseOrder`), Đổi trả RMA (`ReturnRequest` — tự tính tiền hoàn không gồm phí ship, thu hồi điểm & nhập lại kho), Coupon (+ xuất CSV), Đánh giá, Người dùng & Phân quyền, Subscriber (`SubscribersController`), AuditLog.
  - Xuất báo cáo **Excel (ClosedXML) & PDF (QuestPDF)** (`ReportExporter`) theo khoảng ngày hoặc **Toàn bộ thời gian** (`allTime=true`), cùng cảnh báo đơn mới realtime qua SignalR (`AdminHub`).
- **REST API (`/api/*` + `/swagger` ở Development) & Health Check:**
  - `POST /api/auth/token`
  - `GET /api/products`, `GET /api/products/{id}`, `GET /api/products/suggest`
  - `GET /api/orders`, `GET /api/orders/{id}` (JWT Bearer)
  - `GET /api/locations/provinces`, `GET /api/locations/provinces/{provinceCode}/districts`, `GET /api/locations/districts/{districtCode}/wards`, `GET /api/locations/shipping-fee`
  - `GET /health` (kiểm tra kết nối SQLite qua `DatabaseHealthCheck`)

### 4. Tối ưu hiệu năng & Tài nguyên
- **Hình ảnh WebP:** Toàn bộ 128 ảnh sản phẩm & banner trong `wwwroot/user-uploads/` đã chuẩn hóa sang `.webp` (giữ nền trong suốt, giảm từ ~48,1 MB xuống ~6,0 MB; tổng `wwwroot` ~8,3 MB).
- **Bundling & tải có điều kiện:** 7 file CSS storefront được gộp và nén thành 1 bundle `/css/storefront.bundle.css` qua `LigerShark.WebOptimizer.Core` kết hợp HTTP Response Compression; `lenis.min.js` chỉ nạp ở trang chủ; `ai-chat.js` chỉ nạp cho người dùng đã đăng nhập; Service Worker (`sw.js` `v18`) cache app shell gọn nhẹ.
- **Truy vấn & Khởi tạo:** Trang chủ đẩy `.Take(8)` xuống SQL (`GetInStockAsync(8)`) kết hợp MemoryCache 5 phút; logic seed dữ liệu tách riêng vào `AppDataSeeder.cs` giúp `Program.cs` gọn sạch.

---

## Yêu cầu & Cách chạy

### Chạy local bằng .NET 8 SDK
- **[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)** (hoặc mới hơn)

```powershell
# 1. Cài dependencies & chạy ứng dụng (DB SQLite tự động migrate + seed dữ liệu mẫu khi khởi động)
dotnet restore TaiNgheVN.sln
dotnet run --project TaiNgheVN.Web

# Hoặc chạy kèm hot-reload:
dotnet watch --project TaiNgheVN.Web
```

Mở trình duyệt tại: **`http://localhost:5037`** (Swagger API: `http://localhost:5037/swagger`).

### Chạy bằng Docker Compose

```powershell
docker compose up -d --build
```

- Truy cập tại `http://localhost:5037` (container map cổng `5037:8080`, dùng named volumes `sqlite-data`, `dataprotection-keys`, `user-uploads`).
- Container mặc định chạy `ASPNETCORE_ENVIRONMENT=Production`, vì vậy bắt buộc truyền `Email__Smtp__Username` và `Email__Smtp__Password` qua biến môi trường (và khuyến nghị cấu hình `VietQR__*`, `Jwt__Key` nếu dùng chuyển khoản VietQR / Mobile API).

### Tài khoản demo (Development)
- **Admin:** `admin@tainghe.vn` / `Admin@123`
- **Khách hàng:** `khach@tainghe.vn` / `User@123`

### Cấu hình dịch vụ bên ngoài (khuyến nghị dùng `dotnet user-secrets` ở máy local hoặc biến môi trường khi deploy)

```powershell
dotnet user-secrets init --project TaiNgheVN.Web

# Gmail SMTP (Development/Testing: tùy chọn — thiếu sẽ lưu file HTML tại wwwroot/sent-emails/;
# Production/Staging: BẮT BUỘC qua env Email__Smtp__Username / Email__Smtp__Password, thiếu sẽ fail-fast khi khởi động)
dotnet user-secrets set "Email:Smtp:Username" "<gmail>" --project TaiNgheVN.Web
dotnet user-secrets set "Email:Smtp:Password" "<app-password-16-ky-tu>" --project TaiNgheVN.Web

# JWT mobile API (tùy chọn — thiếu/ngắn hơn 32 ký tự thì /api/auth/token và /api/orders đều trả 503 JSON fail-closed)
dotnet user-secrets set "Jwt:Key" "<secret-toi-thieu-32-ky-tu>" --project TaiNgheVN.Web

# Google & Facebook OAuth (tùy chọn — thiếu thì nút tương ứng tự ẩn)
dotnet user-secrets set "Authentication:Google:ClientId" "<client-id>" --project TaiNgheVN.Web
dotnet user-secrets set "Authentication:Google:ClientSecret" "<client-secret>" --project TaiNgheVN.Web
dotnet user-secrets set "Authentication:Facebook:AppId" "<app-id>" --project TaiNgheVN.Web
dotnet user-secrets set "Authentication:Facebook:AppSecret" "<app-secret>" --project TaiNgheVN.Web

# VietQR ngân hàng (Production/Staging: BẮT BUỘC nếu bật chuyển khoản — thiếu sẽ từ chối BankTransfer;
# chỉ Development mới fallback sang PaymentSimulator)
dotnet user-secrets set "VietQR:BankId" "MB" --project TaiNgheVN.Web
dotnet user-secrets set "VietQR:BankName" "MBBank" --project TaiNgheVN.Web
dotnet user-secrets set "VietQR:AccountNo" "<so-tai-khoan>" --project TaiNgheVN.Web
dotnet user-secrets set "VietQR:AccountName" "<TEN CHU TAI KHOAN>" --project TaiNgheVN.Web
```

### Reverse proxy, `X-Forwarded-For` & rate limiting

- **Mặc định (`ForwardedHeaders:Enabled=false`)**: dùng cho `dotnet run`/Kestrel trực tiếp và `docker-compose.yml`
  (`5037:8080`, không có reverse proxy). App **không** bật `UseForwardedHeaders`, nên header `X-Forwarded-For`
  do client gửi bị bỏ qua; rate limit (`global` 200/phút, `auth` 10/phút, `checkout` 15/phút) partition theo IP kết nối thật.
- **Chỉ bật khi thực sự đứng sau reverse proxy tin cậy** (nginx, Traefik, Cloudflare Tunnel, ALB...). Khi bật,
  bắt buộc khai báo tối thiểu một `KnownProxies` (IP cụ thể) hoặc `KnownNetworks` (CIDR chuẩn, host-bit = 0);
  thiếu hoặc sai định dạng app sẽ **fail-fast khi khởi động** (không bao giờ clear danh sách để tin mọi peer):

```powershell
# Ví dụ nginx trên cùng máy (peer loopback)
$env:ForwardedHeaders__Enabled = "true"
$env:ForwardedHeaders__KnownProxies__0 = "127.0.0.1"
# Hoặc dải mạng Docker/private của proxy (CIDR chuẩn)
# $env:ForwardedHeaders__KnownNetworks__0 = "172.18.0.0/16"
# (tùy chọn) số hop proxy tin cậy, mặc định 1, tối đa 10
# $env:ForwardedHeaders__ForwardLimit = "1"
```

- Proxy phải ghi/append `X-Forwarded-For` và `X-Forwarded-Proto` đúng chuẩn; rate limiter dùng client IP đã được
  `ForwardedHeadersMiddleware` resolve từ peer tin cậy (chạy trước `UseRateLimiter`), không đọc trực tiếp header.
- Không dùng biến `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` để tin header từ mọi peer; dùng cấu hình `ForwardedHeaders` ở trên.
  Khi `ForwardedHeaders:Enabled=false` (mặc định), app luôn đăng ký `ForwardedHeadersOptions` với `ForwardedHeaders.None`
  và danh sách tin cậy rỗng nên biến môi trường `ASPNETCORE_FORWARDEDHEADERS_ENABLED`/`FORWARDEDHEADERS_ENABLED` cũng bị vô hiệu hóa.
- `KnownNetworks` bắt buộc CIDR chuẩn (host bit = 0, prefix 1..32 IPv4 hoặc 1..128 IPv6); các dải `/0` (`0.0.0.0/0`, `::/0`) bị từ chối.
- Khi `ForwardedHeaders:Enabled=false` mà vẫn có proxy phía trước, mọi request sẽ bị tính chung partition theo IP proxy
  (dễ bị 429 oan) — hãy khai báo đúng proxy tin cậy thay vì bật tin mọi peer.

### Khởi động nhanh toàn bộ stack AI + SQL Server (1 lệnh trên Windows)

```powershell
# Tự kiểm tra/khởi động MSSQL$SQLEXPRESS, Qdrant (6333), Ollama (11434) và TaiNgheVN.Web (5199)
.\scripts\start-dev-ai.ps1
```

---

## Chạy kiểm thử tự động & EF Migrations

```powershell
# Chạy toàn bộ unit & integration tests (SQLite)
dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj -c Release

# Chạy smoke test migration & seeder trực tiếp trên MS SQL Server
$env:RUN_SQLSERVER_TESTS = "true"
dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj -c Release --filter "FullyQualifiedName~SqlServerMigrationSmokeTests"

# Tạo EF Core migration cho SQLite
dotnet ef migrations add <MigrationName> --context AppDbContext --project TaiNgheVN.Infrastructure --startup-project TaiNgheVN.Web --output-dir Migrations

# Tạo EF Core migration cho MS SQL Server
dotnet ef migrations add <MigrationName> --context SqlServerAppDbContext --project TaiNgheVN.Infrastructure --startup-project TaiNgheVN.Web --output-dir Migrations/SqlServer
```

> **Hỗ trợ Dual-DB (SQLite & MS SQL Server):** Ứng dụng hỗ trợ chạy trên cả **SQLite** (mặc định qua `AppDbContext`) và **MS SQL Server** (cấu hình `Database:Provider = "SqlServer"` qua `SqlServerAppDbContext`, đã có sẵn bộ migration riêng tại `TaiNgheVN.Infrastructure/Migrations/SqlServer` và job CI tự động kiểm chứng trên SQL Server 2022).

> **Vị trí DB canonical:** ở môi trường dev là `TaiNgheVN.Web/TaiNgheVN.db`. `ConnectionStrings:DefaultConnection = "Data Source=TaiNgheVN.db"` là đường dẫn tương đối và được ứng dụng chuẩn hóa theo app content root (`TaiNgheVN.Web` khi chạy source/build, thư mục app khi publish) — không phụ thuộc CWD, nên chạy từ repo root hay `TaiNgheVN.Web` đều dùng cùng một file. Khi deploy/Docker hãy đặt đường dẫn tuyệt đối qua `ConnectionStrings__DefaultConnection` (Docker mặc định `/app/data/TaiNgheVN.db`). Không dùng/tạo file `TaiNgheVN.db` ở repo root; nếu còn bản cũ, xóa hoặc chuyển ra ngoài đường dẫn chạy.

## License

MIT
