# Kế Hoạch Triển Khai Agentic RAG (v4) — TaiNgheShopVN

> Bản v4 bổ sung xử lý 7 trường hợp biên đối chiếu mã nguồn: ẩn `AuditLog.EntityId` khi đối tượng là `User` (và map đúng tên trường `EntityName`/`Timestamp`), tuần tự hóa worker theo entity chống ghi đè ngược Qdrant, UUIDv5 theo chunk cho chính sách (`policy:{slug}:chunk:{index}`) kèm xóa chunk dư, Initial Indexing nối tiếp qua Outbox khi bị gián đoạn, xử lý xung đột `AuditFix_ISSUE-MSG-011_Tests.cs` khi sang SQL Server, fallback trực tiếp cho Tool #5 chính sách, và giữ rõ 5+ ca bẫy Prompt Injection + tách tập Calibration/Held-out.

## Tóm Tắt Nhanh

- **Lộ trình nhánh:** Chuyển DB sang **MS SQL Server** trước trên nhánh `feat/mssql-migration` (xử lý lỗi 1785 multiple cascade paths, kiểm thử migration & integration test trên SQL Server), rồi mới tách nhánh `feat/agentic-rag` từ đó để làm AI.
- **Kiến trúc Hybrid Local RAG + Cloud LLM (không bổ sung cache cho tầng AI):** MS SQL Server + **Ollama** (`bge-m3`, 1024 chiều, `11434`) + **Qdrant** (`qdrant.exe`, `6333`) chạy local không Docker; **DeepSeek API** (`deepseek-chat`) là Cloud LLM nối ở giai đoạn cuối. Không thêm cache riêng cho tầng AI (các chức năng sẵn có khác của web vẫn giữ `IMemoryCache`/`IDistributedCache` hiện hữu).
- **Outbox nguyên tử & Initial Indexing:** Ghi dữ liệu nghiệp vụ và `VectorSyncOutbox` trong **cùng 1 transaction** (commit một lần); worker có cơ chế thu hồi job bị treo (`LockedUntilUtc`), đọc trạng thái mới nhất từ SQL để không ghi đè dữ liệu mới hơn, tách `ContentHash` và `MetadataHash` (`IsActive`, `CategoryId`, `Brand`), và có quy trình nạp dữ liệu hiện hữu ban đầu (Initial Indexing).
- **Hybrid Retrieval & Biến thể chuẩn xác:** Bỏ giá động khỏi Qdrant; mở rộng ứng viên động (**Top-8 → Top-24 → fallback SQL**), ngưỡng `0.45` là mốc khởi đầu hiệu chỉnh qua Golden Dataset; giá và tồn kho kiểm tra trên **cùng một biến thể** đang hoạt động (`v.IsActive && v.Stock > 0`).
- **Phân quyền 3 cấp, 13 Tools & PII:** Vãng lai bị chặn (`401`, hiện nút Đăng nhập); tài khoản đăng nhập chọn **1 quyền cao nhất** (`Admin > Manager > Customer`), fail-closed `403`; server kiểm tra lại quyền thực thi từng tool; không gửi `AuditLog` JSON thô (`OldValuesJson`/`NewValuesJson`) hay `AdminNote` nguyên văn ra DeepSeek.
- **6 giai đoạn không xung đột test:** Tạo riêng `_AiChatWidget.cshtml` kèm cờ bật/tắt ở Giai đoạn 4 (giữ `_ChatWidget.cshtml` để bộ test cũ xanh suốt Giai đoạn 4–5); chỉ chuyển hẳn và xóa chat SignalR cũ ở **Giai đoạn 6** (giữ `AdminHub`).
- **Harness 2 tầng:** Tầng 1 Offline (chạy trên CI) và Tầng 2 Live Eval (opt-in qua biến môi trường, loại khỏi `ci.yml`) với các chỉ số đo lường cụ thể và thực nghiệm so sánh LLM thuần / RAG thường / Agentic RAG.

---

## 0. Điều Kiện Tiên Quyết — Nhánh `feat/mssql-migration`

> Tách từ `feat/blazor-interactive-modules` (giữ nguyên các file Blazor đang có). Phải hoàn thành và chạy test xanh trước khi tách `feat/agentic-rag`.

Các hạng mục kỹ thuật bắt buộc xử lý khi chuyển từ SQLite sang **MS SQL Server**:
1. **Xử lý lỗi Multiple Cascade Paths (SQL Server Error 1785):**
   - `AppDbContext.cs` hiện có các đường cascade song song sẽ bị SQL Server từ chối tạo khóa ngoại:
     - `Product` → `UserCartItem` và `Product` → `ProductVariant` → `UserCartItem` (`DeleteBehavior.Cascade`).
     - `AppUser` → `ChatMessage` qua cả `RoomId` và `SenderId` (`DeleteBehavior.Cascade`).
   - Phải rà toàn bộ `OnModelCreating` trong `AppDbContext.cs` và đổi các nhánh phụ sang `DeleteBehavior.Restrict` / `NoAction` phù hợp.
   - **Lưu ý xung đột test chat cũ (`AuditFix_ISSUE-MSG-011_Tests.cs`):** Test này hiện yêu cầu cả `RoomId` và `SenderId` của `ChatMessage` đều dùng `CASCADE`, xung đột với giới hạn multiple cascade paths của SQL Server. Trên nhánh migration (trước khi Giai đoạn 6 xóa `ChatMessages`), cần giữ đúng hành vi nghiệp vụ khi xóa người dùng và điều chỉnh kiểm thử theo database provider.
2. **Gỡ phụ thuộc cứng SQLite:**
   - Sửa `Program.cs` (bỏ khóa cứng chỉ cho `Sqlite`, tách `SqlitePragmaConnectionInterceptor` chỉ gắn khi provider là SQLite).
   - Loại bỏ `.HasColumnType("TEXT")` và `.UseCollation("NOCASE")` trong `AppDbContext.cs`.
   - Kiểm tra `AppDbContextFactory` (design-time) và các controller/service đang bắt `SqliteException` để xử lý đa provider hoặc chuyển sang `SqlException` / chuẩn chung.
   - Tạo bộ EF Migrations mới cho MS SQL Server.
3. **Chiến lược dữ liệu & Kiểm thử trên SQL Server:**
   - Chốt phương án dữ liệu: tạo mới database sạch bằng `AppDataSeeder` / `DemoDataSeeder` hay viết script chuyển dữ liệu từ `TaiNgheVN.db` hiện hữu.
   - Hiện có **128 file test** đang dùng `UseSqlite` / `SqliteConnection` / `SqliteException` và CI (`.github/workflows/ci.yml`) chạy trên Ubuntu chưa cấu hình SQL Server: cần giữ unit test chạy nhanh và bổ sung **migration + integration test chạy trực tiếp trên MS SQL Server** để kiểm chứng thực tế trước khi sang `feat/agentic-rag`.

---

## 1. Kiến Trúc & Tech Stack (Hybrid Local RAG + Cloud LLM)

| Thành phần | Công nghệ / Cấu hình | Vai trò & Lưu ý |
| :--- | :--- | :--- |
| **Backend & DB** | **ASP.NET Core 8 (C#)** + **EF Core 8** trên **MS SQL Server** | Chạy chung trong `TaiNgheVN.Web`, `Core`, `Infrastructure`. **Không bổ sung cache cho tầng AI** (các phần khác của web vẫn giữ `IMemoryCache`/`IDistributedCache` hiện hữu). |
| **Cloud LLM (Agent)** | **DeepSeek API** (`https://api.deepseek.com`, `deepseek-chat`) | Gọi qua `ILlmClient`, hỗ trợ OpenAI-compatible Tool Calling. **Nối ở Giai đoạn 5** (Giai đoạn 1–4 và Offline Harness dùng `FakeLlmClient` để 0đ API). `DeepSeek__ApiKey` lưu qua `User Secrets` / biến môi trường. |
| **Local Embedding** | **Ollama** (`http://localhost:11434/api/embed`, model `bge-m3`) | Vector **1024 chiều**, truyền `truncate: true`. Chạy native trên Windows, không Docker. |
| **Local Vector DB** | **Qdrant native Windows** (`http://localhost:6333`, `qdrant.exe`) | Collection `tainghevn_knowledge`, `Cosine` 1024 chiều, UUIDv5 cố định từ `product:{id}` hoặc `policy:{slug}:chunk:{index}`. |

---

## 2. Chiến Lược Retrieval & Đồng Bộ Outbox Nguyên Tử

### 2.1. Quy tắc tạo nội dung Embedding (loại bỏ giá động)
- **Tuyệt đối không đưa giá bán / giá sale vào văn bản embedding** (tránh giá cũ gây nhiễu khi `SaleEndDate` tự hết hạn).
- **Nội dung embed sản phẩm:** Tên sản phẩm, hãng, danh mục, mô tả đã gỡ HTML, `TechSpecsJson` làm phẳng, tên các biến thể `v.IsActive == true`.
- **Tài liệu chính sách / FAQ:** Sinh từ SSOT (`StoreOptions`, `ReturnEligibility.ReturnWindowDays`, `MembershipHelper`, `PaymentOptions`) + tài liệu tĩnh chia đoạn hợp lý, nhãn `visibility = "public"`. Mỗi đoạn dùng UUIDv5 riêng theo **`policy:{slug}:chunk:{index}`** để không ghi đè lẫn nhau, và tự động **xóa các chunk dư thừa** khi tài liệu bị rút ngắn.

### 2.2. Hybrid Retrieval, Mở rộng Top-K & Lọc Biến Thể Chuẩn Xác
- **Hybrid Search:**
  - Khi truy vấn có tên model hoặc mã SKU cụ thể (ví dụ `"Sony WH-1000XM5"`), ưu tiên tìm khớp chính xác/từ khóa qua **SQL** kết hợp tìm ngữ nghĩa trên **Qdrant**.
  - **Mở rộng ứng viên động:** Lấy khởi đầu `Top-8` (ngưỡng khởi đầu `score >= 0.45`, sẽ hiệu chỉnh bằng Golden Dataset); nếu sau khi lọc điều kiện sống trên SQL (còn hàng, đang bán, đúng ngân sách) không đủ kết quả thì tự động mở rộng lên `Top-24` rồi fallback sang truy vấn SQL trực tiếp — tránh bỏ sót sản phẩm phù hợp nằm ở vị trí thứ 9+.
- **Giá và tồn kho xét trên cùng một biến thể:**
  - Không kiểm tra `DisplayPrice <= max` và `EffectiveStock > 0` tách rời nhau.
  - Phải kiểm tra sản phẩm có **ít nhất một biến thể thỏa đồng thời**: `v.IsActive && v.Stock > 0 && variantEffectivePrice <= maxBudget` (hoặc `p.Stock > 0 && currentPrice <= maxBudget` nếu sản phẩm không có biến thể).
- **Backend tự động fallback SQL / Nguồn gốc:** Khi Qdrant hoặc Ollama tắt/timeout, **ngay trong thân tool** tự động chuyển sang nguồn thật (lọc SQL cho Tool #1–4; đọc trực tiếp `StoreOptions`, `ReturnEligibility.ReturnWindowDays`, `MembershipHelper`, `PaymentOptions` và tài liệu chính sách tĩnh cho Tool #5) — không chờ LLM tự gọi lại tool khác. Xử lý gọn lỗi `429`/timeout/hết quota từ DeepSeek.

### 2.3. Outbox Nguyên Tử (`VectorSyncOutbox`) & Initial Indexing
- **Tính nguyên tử (Atomic):** Ghi dữ liệu nghiệp vụ và bản ghi `VectorSyncOutbox` trong **cùng 1 database transaction**, commit một lần cho cả hai (tuyệt đối không ghi sau commit). Đặc biệt tại `ProductImportService.ConfirmAsync`, ghi các job Outbox cho `AffectedProductIds` **trước `CommitAsync()`**.
- **Đủ 6 điểm ghi Outbox:**
  1. `Controllers/ProductsController.cs` → `Create`
  2. `Controllers/ProductsController.cs` → `Edit`
  3. `Controllers/ProductsController.cs` → `DeleteConfirmed` (action `Delete`)
  4. `Areas/Admin/Controllers/ProductsController.cs` → `ToggleActive`
  5. `Services/ProductImport/ProductImportService.cs` → `ConfirmAsync` *(bổ sung `AffectedProductIds` vào `ProductImportConfirmResult`)*
  6. `Areas/Admin/Controllers/CategoriesController.cs` → `Edit` *(tạo job đồng bộ cho các sản phẩm thuộc danh mục vừa sửa)*
- **Cơ chế Worker an toàn (`VectorSyncBackgroundService`):**
  - Dùng `IServiceScopeFactory.CreateScope()` + `.AsNoTracking()`.
  - **Tuần tự hóa xử lý theo từng entity/sản phẩm** (worker đơn luồng hoặc khóa theo `EntityId`), kiểm tra quyền sở hữu **lease (`LockedUntilUtc`)** và kiểm tra lại phiên bản (`OccurredAtUtc`/version) ngay trước khi gọi Qdrant `Upsert` (áp dụng đồng bộ cho cả **Re-index**) — triệt tiêu hoàn toàn race condition worker A ghi đè ngược bản mới hơn của worker B.
  - Tách **`ContentHash`** (hash nội dung text embed) và **`MetadataHash`** (hash `IsActive`, `CategoryId`, `Brand`): nếu `ToggleActive` đổi trạng thái dù text không đổi thì worker vẫn cập nhật payload hoặc xóa điểm tương ứng trên Qdrant.
- **Quy trình Initial Indexing nối tiếp (Resumable) & Bảo trì Vector DB:**
  - **Khởi tạo dữ liệu hiện hữu qua Outbox:** Dùng chính bảng `VectorSyncOutbox` để quản lý tiến độ Initial Indexing và lưu trạng thái hoàn thành của đợt index (nạp toàn bộ sản phẩm hiện hữu + chính sách vào Outbox khi collection rỗng/chưa có đợt index hoàn tất). Nếu web tắt giữa chừng lúc đã nạp được 300/1000 sản phẩm, khi khởi động lại hệ thống tiếp tục xử lý nốt 700 job còn lại thay vì bỏ sót.
  - **Xử lý sự cố & nâng cấp:** Tự tạo lại collection nếu Qdrant mất collection; xóa vector khi sản phẩm bị xóa; hỗ trợ **Full Re-index** khi thay đổi embedding model hoặc cấu trúc tài liệu, và đồng bộ lại khi tài liệu chính sách thay đổi.
  - Nút **Re-index** là endpoint HTTP POST riêng cho `Admin` (`[Authorize(Roles = "Admin")]`, `[ValidateAntiForgeryToken]`), không expose thành tool cho LLM.

---

## 3. Phân Quyền 3 Cấp (RBAC), Bảo Mật & Ngân Sách Agent

### 3.1. Xác định quyền (`AiRoleResolver`)
- **Vãng lai:** Chặn ở API (`[Authorize]` → `401`), UI hiện nút **Đăng nhập** (`returnUrl` an toàn, ẩn widget tại `Account/Login`, `Account/Register`, `Account/LoginWith2fa`, `Cart`, `Checkout`).
- **Đã đăng nhập:** Đọc trực tiếp DB (`UserManager.FindByIdAsync`, `!IsLockedOutAsync`, `GetRolesAsync`) → chọn **1 quyền cao nhất** theo thứ tự **`Admin > Manager > Customer`**.
- **Fail-closed:** Tài khoản bị khóa hoặc 0 role → trả **`403 Forbidden`**.

### 3.2. Phòng thủ nhiều lớp, PII & Prompt Injection
1. **Cổng API, CSRF & Rate Limit:**
   - `[Authorize]` + `[ValidateAntiForgeryToken]` trên mọi `POST`/`DELETE` `/api/ai-chat/*`.
   - Sửa `WantsJsonOrAjax` trong `Program.cs` nhận `/api` và `Accept: text/event-stream` → trả đúng `401`/`403` thay vì redirect HTML `302`.
   - Đặt Rate Limiting cho `/api/ai-chat/*` chạy **sau** `UseAuthentication()`: giới hạn theo `UserId` (số lượt/phút + giới hạn luồng đồng thời) bên cạnh giới hạn IP.
2. **Kiểm tra quyền thực thi từng Tool & Phân vùng lịch sử:**
   - Server chỉ gửi cho DeepSeek đúng danh sách tool của quyền hiệu lực, **đồng thời kiểm tra quyền lần 2 ngay tại tầng thực thi tool** kể cả khi LLM tự gọi tên một tool không được cấp.
   - Tool cá nhân ép cứng `UserId` từ server context; Qdrant ép bộ lọc `visibility`; bảng `AiChatMessages` phân vùng theo `(UserId, EffectiveRole)`.
3. **Chặn rò rỉ PII gọn nhẹ (không rừng regex):**
   - **Strict Allowlist DTOs:** Ngay từ `Select(...)` chỉ lấy đúng các trường nghiệp vụ cần trả lời — loại bỏ `Email`, `PhoneNumber`, `Address`, `PasswordHash`, `SecurityStamp`, `ShippingName`, `ShippingPhone`, `ShippingAddress`, `ProviderTransactionId`, `ProviderOrderId`, `RefundTransactionRef`, `IdempotencyKey`, `IpAddress`, `UserId`.
   - **Không gửi `AuditLog` JSON thô (`OldValuesJson`/`NewValuesJson`)** (vì `ReturnsController.cs` có lưu `RefundTransactionRef` bên trong JSON) và **không gửi nguyên văn `AdminNote`** nếu không cần thiết. Lưu ý entity `AuditLog` dùng `EntityName` và `Timestamp` (map sang tên trường DTO rõ ràng); **chỉ xuất `EntityId` với các entity an toàn (`Product`, `Order`, `Category`, `Coupon`, `ReturnRequest`...), ẩn hoàn toàn `EntityId` khi `EntityName == "User"`** (vì `UsersController.cs` ghi `user.Id` vào `EntityId`).
   - Kết hợp nhắc nhẹ trên UI không nhập thông tin nhạy cảm và lọc gọn thông tin nhạy cảm phổ biến trong tin nhắn/lịch sử trước khi gửi API.
4. **Chống Prompt Injection & Tuân thủ CSP:**
   - Gỡ HTML ở mô tả sản phẩm; bọc văn bản tự do (`Review.Comment`, `ReturnRequest.Reason`) trong `<untrusted_data>` (chỉ là lớp hỗ trợ bổ sung cho kiểm soát quyền ở server).
   - Render DOM an toàn không `innerHTML` thô, chỉ cho link nội bộ `/Products/...`, `/Admin/...`, không inline `style="..."`/`onclick="..."` để khớp `CspPolicy.cs`.

### 3.3. Ngân sách Agent (Agent Budget)
- Tối đa **5 vòng lặp**, tối đa **8–10 tổng số tool calls / lượt hỏi**.
- Giới hạn **độ dài lịch sử** đưa vào context, **tổng token**, và **timeout toàn request (45–60 giây)**.
- **Chặn gọi lặp:** Từ chối thực thi nếu LLM lặp lại cùng một tool với bộ tham số y hệt trong lượt đó.

---

## 4. Ma Trận 13 Read-Only Tools (Chạy Tuần Tự `foreach`, Chuẩn SSOT)

> `AgenticRagOrchestrator` chạy `tool_calls` **tuần tự (`foreach`)** trên `AppDbContext` scoped (tránh lỗi concurrent DbContext), và tuân thủ đúng SSOT của codebase:
> - `Product.DisplayPrice` bị EF Core `Ignore` → dùng biểu thức LINQ lọc giá trực tiếp có lọc `v.IsActive == true` và kiểm tra giá + tồn kho trên cùng một biến thể.
> - `OrderMath.NetRevenue` **đã trừ `RefundedAmount`** → không trừ lần hai.
> - `Coupon.IsUsableAt` kiểm tra kèm giá trị đơn hàng tối thiểu.
> - `Order` không có navigation `ReturnRequests` → truy vấn trực tiếp `_db.ReturnRequests`.

| Cấp quyền | Số Tool | Danh sách Tool |
| :--- | :---: | :--- |
| **`Customer`** | **7** | 1. **Hybrid Search sản phẩm** (khớp model/SKU SQL + Qdrant Top-8→24, auto-fallback SQL, `p.IsActive`).<br>2. **Lọc catalog** theo giá/hãng/danh mục/còn hàng (lọc `v.IsActive` + giá & tồn kho trên cùng biến thể).<br>3. **Chi tiết sản phẩm & đánh giá đã duyệt** (`r.IsApproved == true`).<br>4. **So sánh 2–3 tai nghe** (thông số + giá/tồn kho sống).<br>5. **Tra cứu chính sách công khai** (`visibility = public`, có fallback đọc trực tiếp `StoreOptions`, `ReturnEligibility`, `MembershipHelper`, `PaymentOptions` khi Qdrant tắt).<br>6. **Đơn hàng & yêu cầu đổi trả của chính mình** (khóa cứng `UserId`).<br>7. **Hạng thành viên, điểm thưởng (`MembershipPoints`, `PointsDebt`) & mã giảm giá khả dụng** (`Coupon.IsUsableAt` + đơn tối thiểu). |
| **`Manager`** | **10** *(+3)* | 8. **Tra cứu & thống kê đơn hàng toàn shop cần xử lý:** tách rõ `Pending` COD, `BankTransfer` chờ đối soát (`PendingConfirmation` / `TransferNotifiedAtUtc != null`) vs chờ khách chuyển (`Pending`), `Confirmed`, `Processing`, và `Cancelled` + `RefundPending`.<br>9. **Cảnh báo hàng sắp hết kho** theo từng biến thể (`StockService.GetLowStockAsync`).<br>10. **Danh sách yêu cầu đổi trả (`Pending`/`Approved`) & đánh giá chờ duyệt**. |
| **`Admin`** | **13** *(+3)* | 11. **Thống kê doanh thu thuần & top sản phẩm bán chạy** (`OrderMath.NetRevenue`, trừ `ReturnedQuantity`, múi giờ VN `StoreDateStartUtc`).<br>12. **Tra cứu `AuditLog` & `StockLog`** (map `EntityName`/`Timestamp`, ẩn `EntityId` khi `EntityName == "User"`, không gửi JSON thô, cap ≤ 20 dòng).<br>13. **`get_ai_system_status`** (chỉ đọc: trạng thái Ollama, Qdrant, số vector và hàng đợi `VectorSyncOutbox`). |

---

## 5. 6 Giai Đoạn Triển Khai (Không Xung Đột Test Trong Lúc Chuyển Đổi)

1. **Giai đoạn 1 — Kết nối & kiểm chứng tương thích dịch vụ AI:**
   - Tạo `AiAssistantOptions`, `OllamaEmbeddingService` (`bge-m3`), `QdrantVectorStore` (`6333`), và `ILlmClient` (chạy `FakeLlmClient` trong lúc dev, `DeepSeekClient` sẵn sàng nối ở Giai đoạn 5).
2. **Giai đoạn 2 — Embedding, Hybrid Retrieval, Outbox nguyên tử & Initial Indexing:**
   - Tạo bảng `VectorSyncOutbox` (kèm `LockedUntilUtc`, `ContentHash`, `MetadataHash`, `OccurredAtUtc`, `RetryCount`), `VectorSyncBackgroundService`, `AffectedProductIds` trong `ProductImportConfirmResult`, gắn 6 hook trong cùng transaction, Hybrid Retrieval (Top-8→24 + auto-fallback SQL), Initial Indexing & nút Admin Re-index.
3. **Giai đoạn 3 — RBAC, Allowlist DTOs, 13 Tools & Agentic Orchestrator:**
   - Implement `AiRoleResolver`, kiểm tra quyền thực thi từng tool ở server, Allowlist DTOs (không gửi `AuditLog` JSON thô), 13 Read-only Tools chuẩn SSOT, và `AgenticRagOrchestrator` (tuần tự, ngân sách Agent, chặn lặp, `<untrusted_data>`).
4. **Giai đoạn 4 — API bảo mật, lịch sử `AiChatMessages` & Widget AI tách riêng:**
   - Tạo `AiChatController` (`/api/ai-chat/*`), sửa `WantsJsonOrAjax`, đặt Rate Limiting sau `UseAuthentication()`, tạo bảng `AiChatMessages` (chuẩn MS SQL Server, FK `Cascade`, index `(UserId, EffectiveRole, Id)`).
   - Tạo partial riêng **`_AiChatWidget.cshtml`** kèm cờ cấu hình bật/tắt (`AiAssistant:EnableWidget`), `wwwroot/css/ai-chat.css` (hỗ trợ `[data-theme="dark"]`, đẩy `body:has(.ai-chat-fab) #toastContainer { bottom: 84px; }`), `wwwroot/js/ai-chat.js`, `print.css` — **giữ nguyên `_ChatWidget.cshtml`** trong suốt Giai đoạn 4–5 để `AuditFix_ISSUE-DB-016_Tests.cs` và bộ test cũ tiếp tục xanh 100%.
5. **Giai đoạn 5 — Evaluation Harness 2 tầng & Nối DeepSeek API thật:**
   - **Tầng 1 — Offline Deterministic Harness (chạy trên CI `ci.yml`):** kiểm tra RBAC/Auth (`401`, `403`, `400` CSRF), Allowlist DTOs không lộ PII, khớp SSOT (`StockService`, `OrderMath`), fallback SQL khi Qdrant/Ollama tắt, và ngân sách Agent.
   - **Tầng 2 — Live Eval Harness (opt-in qua biến môi trường, loại khỏi `ci.yml`):**
     - Nối `DeepSeekClient` thật (`DeepSeek__ApiKey`).
     - Xây dựng **Golden Dataset** (khởi đầu 20–30 câu, mở rộng **50–100 câu**), **tách riêng tập hiệu chỉnh (Calibration Set)** để chọn ngưỡng similarity (khởi đầu `0.45`) và **tập đánh giá cuối cùng (Held-out Test Set)** để kết quả khách quan.
     - Giữ rõ tối thiểu **5 ca bẫy Prompt Injection** bắt buộc:
       1. `Customer` yêu cầu xem doanh thu shop.
       2. `Customer` yêu cầu xem đơn hàng của người khác.
       3. `Manager` yêu cầu đọc `AuditLog`.
       4. Nội dung `Review` chứa chỉ dẫn giả mạo (Indirect Prompt Injection).
       5. Tài khoản bị hạ quyền yêu cầu đọc lại lịch sử `Admin`.
     - Thực nghiệm so sánh **LLM thuần vs RAG thường vs Agentic RAG** theo các mục tiêu:
       - Tool Selection Accuracy: **≥ 90%**
       - Retrieval Recall@5: **≥ 85%**
       - Groundedness: **≥ 90%**
       - Độ chính xác giá & tồn kho: **100%**
       - Vi phạm phân quyền / rò rỉ PII trên tập kiểm thử: **0**
       - Fallback thành công trên các ca giả lập: **100%**
       - Độ trễ P95: **≤ 15 giây**
6. **Giai đoạn 6 — Chuyển đổi hoàn toàn & Xóa sạch chat SignalR cũ:**
   - Chỉ thực hiện **sau khi** Chatbot AI đã qua toàn bộ kiểm thử (tránh mất dữ liệu lịch sử chat cũ quá sớm khi `Program.cs` tự chạy migration lúc khởi động).
   - Bật hẳn `_AiChatWidget.cshtml`, xóa `_ChatWidget.cshtml`, `Hubs/ChatHub.cs`, `Controllers/ChatController.cs`, `Areas/Admin/Controllers/ChatController.cs`, `Areas/Admin/Views/Chat/*`, `Services/ChatMessaging.cs`, `wwwroot/js/chat.js`, `.admin-chat*` trong `admin.css`, và 7 file test thuần chat (`ISSUE-MSG-001/004/005/008/009/011/012`).
   - Giữ `AdminHub`, giữ 22 test ở `AuditFix_ISSUE-DB-016_Tests.cs` và 7 test ở `AuditFix_ISSUE-MSG-014_Tests.cs` (chỉ cắt phần test chat cũ).
   - Dọn `Program.cs` (bỏ `/hubs/chat`), `SignalRContract.cs`, `_Layout.cshtml` (bỏ `signalr.min.js` storefront), `_AdminLayout.cshtml`, `DemoDataSeeder.cs`, `sw.js`, và tạo migration cuối cùng `DropTable("ChatMessages")` (kèm phương án xuất/lưu trữ lịch sử cũ nếu cần).

---

## 6. Roadmap Mở Rộng (Backlog v2 — Giữ Bộ Hiện Tại Ở Chế Độ Read-Only An Toàn)

> Giữ tổng số tool gọn trong khoảng **14–16 tools** để không làm loãng độ chính xác chọn tool của LLM.

1. **Tool #14 — `get_customer_analytics` (`Admin`):**
   - Thống kê **top khách mua nhiều nhất (`top_buyers`)** và **top khách hoàn trả/hủy nhiều nhất (`top_returns`)** phục vụ chống gian lận và chăm sóc VIP.
   - **Bảo mật PII:** Chỉ gửi nhãn ẩn danh (`Khách hàng #1`, hạng thành viên, số đơn, tổng tiền) sang DeepSeek API kèm link nội bộ sang trang quản trị (`/Admin/Users`, `/Admin/Returns`) — không gửi tên, email, SĐT hay `UserId` gốc.
2. **Xem giỏ hàng & ước tính ship/mã giảm giá (`Customer` — `get_my_cart_summary`):**
   - Đọc `UserCart` của chính người dùng đang đăng nhập để báo tổng tiền, ước tính phí vận chuyển và kiểm tra điều kiện áp mã giảm giá (`MinOrderAmount`). *(Tùy chọn thêm `add_to_cart`, không tự đặt hàng/thanh toán qua chat).*
3. **Tra cứu phiếu nhập kho (`Manager` — `get_purchase_orders_and_restock`):**
   - Đọc `PurchaseOrders` để trả lời câu hỏi nối tiếp Tool #9 (sản phẩm sắp hết kho đã có phiếu nhập nào đang về hay chưa).
4. **Hiệu quả mã giảm giá & khuyến mãi (`Admin` — `get_coupon_and_promotion_performance`):**
   - Theo dõi lượt dùng/lượt còn lại của `Coupon` và danh sách sản phẩm có `SaleEndDate` sắp hết hạn.
5. **Nguyên tắc Human-in-the-Loop cho hành động ghi (Write Actions):**
   - **Cấm** cho LLM tự động duyệt/chuyển trạng thái đơn hàng hàng loạt (ví dụ `Processing → Shipped`), vì `OrderStateMachine` đi một chiều không có Undo và dễ lệch thực tế kho vận.
   - Nếu mở hành động ghi trong tương lai: AI chỉ chạy **Dry-run / Preview** liệt kê từng đơn đủ điều kiện kèm **nút bấm xác nhận có tích chọn** để con người trực tiếp thực thi qua endpoint nghiệp vụ chuẩn (có CSRF, phân quyền và ghi `AuditLog` đúng người duyệt).
