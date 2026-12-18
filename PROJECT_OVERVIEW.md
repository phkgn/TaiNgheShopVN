# TaiNgheVN — Tổng quan hệ thống

> Website thương mại điện tử bán tai nghe — ASP.NET Core 8 MVC + Clean Architecture + SQLite

---

## 📐 Kiến trúc tổng thể

```
TaiNgheVN.sln
├── TaiNgheVN.Core              → Domain Layer (Entities, Interfaces, Models)
├── TaiNgheVN.Infrastructure    → Data Layer (EF Core, Repositories, Services)
└── TaiNgheVN.Web               → Presentation Layer (Controllers, Views, Areas)
```

| Layer | Phụ thuộc | Chức năng |
|-------|-----------|-----------|
| **Core** | Không phụ thuộc | Entity, Interface, Model thuần túy |
| **Infrastructure** | → Core | EF Core DbContext, Repository, FileStorage, Email |
| **Web** | → Core + Infrastructure | Controllers, Views, DI, Middleware |

**Tech Stack:** .NET 8, EF Core 8, SQLite, ASP.NET Identity, SignalR, Bootstrap 5, jQuery

---

## 🗄️ Sơ đồ Database (Entity Relationship)

```
┌───────────────────────────────────────────────────────────────────────────┐
│                           ASP.NET IDENTITY                               │
│  ┌──────────┐  ┌──────────────┐  ┌────────────┐  ┌──────────────────┐   │
│  │ AspNetRoles│  │AspNetUserRoles│  │AspNetUsers │  │AspNetUserClaims │   │
│  │           │  │              │  │ (AppUser)  │  │  + Logins/Tokens │   │
│  └──────────┘  └──────────────┘  └─────┬──────┘  └──────────────────┘   │
└─────────────────────────────────────────┼────────────────────────────────┘
                                          │
                    ┌─────────────────────┼─────────────────────┐
                    │                     │                     │
              ┌─────▼──────┐      ┌───────▼───────┐    ┌───────▼───────┐
              │ WishlistItem│      │    Order      │    │   UserCart    │
              │─────────────│      │───────────────│    │───────────────│
              │ UserId (FK) │      │ UserId (FK)   │    │ UserId (FK)   │
              │ ProductId(FK)│     │ Status        │    │ UpdatedDate   │
              │ AddedDate   │      │ Total         │    └───────┬───────┘
              └─────┬──────┘      │ DiscountedTotal│            │
                    │              │ CouponCode    │    ┌───────▼───────┐
                    │              │ ShippingName   │    │ UserCartItem  │
                    │              │ ShippingAddress│    │───────────────│
                    │              │ PaymentMethod  │    │ UserCartId(FK)│
                    │              └───────┬───────┘    │ ProductId(FK) │
                    │                      │            │ VariantId     │
                    │              ┌───────▼───────┐    │ Quantity      │
                    │              │  OrderItem    │    └───────────────┘
                    │              │───────────────│
                    │              │ OrderId (FK)  │
                    │              │ ProductId(FK) │
                    │              │ Quantity      │
                    │              │ UnitPrice     │
                    │              └───────┬───────┘
                    │                      │
              ┌─────▼──────────────────────▼──────┐
              │            Product                │
              │───────────────────────────────────│
              │ Name, Price, SalePrice, SaleEndDate│
              │ Brand, Stock, Description          │
              │ TechSpecsJson, ImageUrl            │
              │ CategoryId (FK), ConcurrencyStamp  │
              └──┬──────────┬──────────┬──────────┘
                 │          │          │
        ┌────────▼───┐ ┌───▼────────┐ ┌▼────────────┐
        │ProductImage│ │ProductVariant│ │   Review    │
        │────────────│ │─────────────│ │─────────────│
        │ ImageUrl   │ │ Color       │ │ UserId (FK) │
        │ SortOrder  │ │ OptionName  │ │ Rating (1-5)│
        └────────────┘ │ PriceType   │ │ Comment     │
                       │ Price       │ │ IsApproved  │
                       │ ExtraPrice  │ └─────────────┘
                       │ Stock, SKU  │
                       └─────────────┘

┌──────────┐   ┌────────────┐   ┌────────────┐
│ Category │   │   Coupon   │   │   Banner   │
│──────────│   │────────────│   │────────────│
│ Name     │   │ Code       │   │ Title      │
│ SortOrder│   │ DiscountPct│   │ ImageUrl   │
│ ImageUrl │   │ MinOrder   │   │ LinkUrl    │
└──────────┘   │ MaxUsage   │   │ IsActive   │
               │ ExpiryDate │   │ SortOrder  │
               └────────────┘   └────────────┘

┌────────────┐
│ Subscriber │
│────────────│
│ Email      │
│ IsActive   │
└────────────┘
```

---

## 📋 Chi tiết các Entity

### AppUser (kế thừa IdentityUser)

| Trường | Kiểu | Mô tả |
|--------|------|-------|
| FullName | string (max 100) | Họ tên |
| Address | string? (max 300) | Địa chỉ |
| MembershipPoints | int | Điểm tích lũy (1 điểm / 10.000₫) |
| *MembershipLevel* | enum (computed) | Bronze / Silver / Gold |
| *DiscountPercent* | int (computed) | 0% / 5% / 10% |

### Product

| Trường | Kiểu | Mô tả |
|--------|------|-------|
| Id | int | PK |
| Name | string (max 200) | Tên sản phẩm |
| Price | long | Giá gốc (VND) |
| SalePrice | long? | Giá khuyến mãi |
| SaleEndDate | DateTime? | Hạn KM |
| Brand | string? (max 100) | Thương hiệu |
| Description | string? | Mô tả HTML |
| TechSpecsJson | string? | Thông số kỹ thuật (JSON) |
| Stock | int | Tồn kho (auto-sync nếu có variant) |
| ImageUrl | string? | Ảnh chính |
| CategoryId | int? (FK) | Danh mục |
| ConcurrencyStamp | string | Optimistic concurrency |
| CreatedDate | DateTime | Ngày tạo |
| **Computed:** | | |
| *CurrentPrice* | long | SalePrice nếu đang giảm, ngược lại Price |
| *IsOnSale* | bool | Đang giảm giá? |
| *MinVariantPrice* | long? | Giá variant thấp nhất |
| *DisplayPrice* | long | Giá hiển thị (variant hoặc product) |

### ProductVariant

| Trường | Kiểu | Mô tả |
|--------|------|-------|
| Id | int | PK |
| ProductId | int (FK) | Sản phẩm cha |
| Color | string (max 50) | Màu sắc |
| OptionName | string (max 100) | Tùy chọn (vd: "Có Mic - 3.5mm") |
| PriceType | string | `"fixed"` / `"base"` / `"extra"` |
| Price | long | Giá riêng (khi PriceType = fixed) |
| ExtraPrice | long | Phụ thu (khi PriceType = extra) |
| Stock | int | Tồn kho riêng |
| SKU | string (unique) | Mã SKU |
| **Computed:** | | |
| *EffectivePrice* | long | Giá thực tế theo PriceType |

**PriceType logic:**
- `"fixed"` → Giá riêng, không bị ảnh hưởng khi sale
- `"base"` → Theo Product.CurrentPrice (tự động giảm khi sale)
- `"extra"` → Product.CurrentPrice + ExtraPrice

### Order

| Trường | Kiểu | Mô tả |
|--------|------|-------|
| Id | int | PK |
| UserId | string? (FK) | Người đặt |
| OrderDate | DateTime | Ngày đặt |
| Total | long | Tổng trước giảm |
| DiscountedTotal | long | Tổng sau giảm |
| DiscountPercent | int | % giảm membership (snapshot) |
| CouponCode | string? | Mã coupon đã dùng |
| CouponDiscountPercent | int | % giảm coupon (snapshot) |
| PointsEarned | int | Điểm nhận được |
| Status | OrderStatus | Trạng thái đơn |
| ShippingName/Address/Phone | string | Thông tin giao hàng |
| PaymentMethod | PaymentMethod | COD / BankTransfer |

### OrderStatus Flow

```
    ┌──────────┐     ┌───────────┐     ┌────────────┐     ┌─────────┐     ┌───────────┐
    │ Pending  │────►│ Confirmed │────►│ Processing │────►│ Shipped │────►│ Delivered │
    └────┬─────┘     └─────┬─────┘     └──────┬─────┘     └─────────┘     └───────────┘
         │                 │                   │
         ▼                 ▼                   ▼
    ┌────────────────────────────────────────────┐
    │              Cancelled                     │
    │  (hoàn lại stock khi hủy)                  │
    └────────────────────────────────────────────┘
```

### Các entity phụ

| Entity | Mô tả |
|--------|-------|
| **Category** | Danh mục SP (Over-ear, In-ear, Gaming, Sport) |
| **ProductImage** | Ảnh gallery (ProductId FK, ImageUrl, SortOrder) |
| **Review** | Đánh giá (UserId + ProductId unique, Rating 1-5, IsApproved) |
| **WishlistItem** | Yêu thích (UserId + ProductId unique) |
| **UserCart** | Giỏ hàng DB (1 cart / user) |
| **UserCartItem** | Item trong giỏ (ProductId, VariantId, Quantity) |
| **Coupon** | Mã giảm giá (Code unique, %, min order, max usage, expiry) |
| **Banner** | Banner quảng cáo (Title, ImageUrl, active, date range) |
| **Subscriber** | Email đăng ký nhận tin |

---

## 🔐 Phân quyền (Roles)

| Role | Quyền |
|------|-------|
| **Admin** | Toàn quyền: quản lý user, banner, SP, đơn hàng, danh mục, review |
| **Manager** | Dashboard, đơn hàng, sản phẩm, danh mục, review |
| **Customer** | Mua hàng, thanh toán, wishlist, đánh giá, xem profile |
| *Anonymous* | Duyệt SP, giỏ hàng (session), so sánh, đăng ký newsletter |

**Tài khoản mặc định (seed):**
- Admin: `admin@tainghe.vn` / `Admin@123` (Gold, 10.000 điểm)
- Khách: `khach@tainghe.vn` / `User@123` (Silver, 2.000 điểm)

---

## 🔄 Luồng hoạt động chính

### 1. Browsing → Mua hàng

```
Khách truy cập
    │
    ├─► Trang chủ (Banner, SP nổi bật, KM)
    ├─► Danh sách SP (Tìm kiếm, Lọc, Sắp xếp, Phân trang)
    ├─► Chi tiết SP (Gallery, Lightbox, Thông số, Variant, Review)
    │       │
    │       ├─► Chọn variant (Màu + Tùy chọn → Hiển thị giá/tồn kho)
    │       └─► Thêm vào giỏ
    │               │
    │               ▼
    ├─► Giỏ hàng (Session nếu chưa login, DB nếu đã login)
    │       │
    │       ├─► Áp dụng mã giảm giá
    │       ├─► Cập nhật số lượng
    │       └─► Tiến hành thanh toán
    │               │
    │               ├─► [Chưa login] → Redirect Login → Merge cart → Quay lại
    │               │
    │               ▼
    └─► Checkout
            │
            ├─► Nhập thông tin giao hàng
            ├─► Chọn phương thức thanh toán (COD / Bank)
            ├─► Giảm giá tự động: Membership + Coupon
            │
            ▼
        Đặt hàng (Transaction)
            │
            ├─► Trừ stock (product + variant)
            ├─► Tạo Order + OrderItems
            ├─► Cộng điểm membership
            ├─► Tăng coupon usage
            ├─► Xóa giỏ hàng
            ├─► Gửi email xác nhận
            └─► SignalR thông báo Admin
```

### 2. Quản lý đơn hàng (Admin/Manager)

```
Admin nhận thông báo (SignalR real-time)
    │
    ▼
Dashboard (Doanh thu, biểu đồ 30 ngày, top bán, SP sắp hết)
    │
    ▼
Danh sách đơn hàng (Lọc theo trạng thái, tìm kiếm)
    │
    ├─► Xem chi tiết đơn
    ├─► Cập nhật trạng thái (state machine)
    ├─► In hóa đơn
    └─► Hủy đơn → Hoàn stock
```

### 3. Quản lý sản phẩm

```
Admin/Manager
    │
    ├─► Tạo sản phẩm (Ảnh chính + Gallery + Thông số + Variant)
    ├─► Sửa sản phẩm
    │       ├─► Upload/xóa ảnh gallery
    │       ├─► Quản lý variant (thêm/xóa/sửa, PriceType)
    │       ├─► Giảm giá nhanh (% → tự tính SalePrice)
    │       └─► Concurrency check (ConcurrencyStamp)
    └─► Xóa sản phẩm (chặn nếu có đơn hàng)
```

### 4. Hệ thống giỏ hàng (Dual-mode)

```
┌─────────────────┐    Login/Register    ┌──────────────────┐
│  Session Cart   │ ─────────────────►   │    DB Cart       │
│  (Anonymous)    │    Merge items       │  (Authenticated) │
│                 │                      │                  │
│ Cookie-based    │                      │ UserCart table    │
│ Key: productId  │                      │ UserCartItem     │
│   + variantId   │                      │   table          │
└─────────────────┘                      └──────────────────┘
         │                                        │
         └────────────► Checkout ◄────────────────┘
```

### 5. Hệ thống giá variant

```
Product: Price = 2.000.000₫, SalePrice = 1.800.000₫ (đang sale)

Variant A (PriceType = "base"):
  → EffectivePrice = 1.800.000₫ (theo giá sale)

Variant B (PriceType = "extra", ExtraPrice = 50.000):
  → EffectivePrice = 1.800.000₫ + 50.000 = 1.850.000₫

Variant C (PriceType = "fixed", Price = 2.500.000₫):
  → EffectivePrice = 2.500.000₫ (không đổi khi sale)
```

### 6. Membership & Giảm giá

```
┌──────────────────────────────────────────────────┐
│ Cấp bậc      │ Điểm cần   │ Giảm giá │ Badge   │
│───────────────┼────────────┼──────────┼─────────│
│ 🥉 Bronze    │ 0 – 999    │ 0%       │ default │
│ 🥈 Silver    │ 1.000–4.999│ 5%       │ info    │
│ 🥇 Gold      │ 5.000+     │ 10%      │ warning │
└──────────────────────────────────────────────────┘

Tích điểm: 1 điểm / 10.000₫ chi tiêu
Giảm giá áp dụng tự động khi checkout
Coupon cộng thêm (% riêng, có điều kiện)
```

---

## 🗂️ Cấu trúc thư mục chi tiết

```
TaiNgheVN.Core/
├── Entities/
│   ├── AppUser.cs              # User kế thừa IdentityUser
│   ├── Banner.cs               # Banner quảng cáo
│   ├── Category.cs             # Danh mục sản phẩm
│   ├── Coupon.cs               # Mã giảm giá
│   ├── MembershipLevel.cs      # Enum + Helper (Bronze/Silver/Gold)
│   ├── Order.cs                # Đơn hàng + OrderStatus/PaymentMethod enum
│   ├── OrderItem.cs            # Chi tiết đơn hàng
│   ├── Product.cs              # Sản phẩm (+ computed properties)
│   ├── ProductImage.cs         # Ảnh gallery
│   ├── ProductVariant.cs       # Biến thể (PriceType, EffectivePrice)
│   ├── Review.cs               # Đánh giá
│   ├── Subscriber.cs           # Đăng ký nhận tin
│   ├── UserCart.cs             # Giỏ hàng (DB, 1 per user)
│   ├── UserCartItem.cs         # Item trong giỏ
│   └── WishlistItem.cs         # Yêu thích
├── Interfaces/
│   ├── ICartService.cs         # Add/Remove/Update/Get/Clear cart
│   ├── IEmailSender.cs         # SendEmailAsync
│   ├── IFileStorageService.cs  # SaveFile/DeleteFile
│   ├── IOrderRepository.cs     # GetByIdWithItems, GetByStatus
│   ├── IPaymentGateway.cs      # ProcessPayment
│   ├── IProductRepository.cs   # Search, Count, GetRelated, GetOnSale...
│   └── IRepository.cs          # Generic CRUD
└── Models/
    ├── CartItem.cs             # DTO giỏ hàng (session/view)
    ├── FileUploadData.cs       # DTO upload file
    ├── PaginatedList.cs        # Phân trang generic
    └── PaymentResult.cs        # Kết quả thanh toán

TaiNgheVN.Infrastructure/
├── Data/
│   ├── AppDbContext.cs         # DbContext + OnModelCreating + Seed Data
│   └── Migrations/             # EF Core migrations
├── Repositories/
│   ├── OrderRepository.cs
│   ├── ProductRepository.cs
│   └── Repository.cs           # Generic base
└── Services/
    ├── LocalFileEmailSender.cs # Lưu email ra file HTML
    ├── LocalFileStorageService.cs # Upload ảnh lên wwwroot/user-uploads/
    └── MockPaymentService.cs   # Thanh toán giả lập

TaiNgheVN.Web/
├── Areas/Admin/
│   ├── Controllers/
│   │   ├── BannersController.cs    # CRUD banner (Admin only)
│   │   ├── CategoriesController.cs # CRUD danh mục
│   │   ├── DashboardController.cs  # Tổng quan, biểu đồ, thống kê
│   │   ├── OrdersController.cs     # Quản lý đơn + trạng thái
│   │   ├── ReviewsController.cs    # Duyệt/xóa review
│   │   └── UsersController.cs      # Quản lý user + role (Admin only)
│   ├── Models/                     # Admin ViewModels
│   └── Views/                      # Admin Views + _AdminLayout
├── Controllers/
│   ├── AccountController.cs        # Login, Register, Profile, MyOrders
│   ├── CartController.cs           # Giỏ hàng + Coupon
│   ├── CheckoutController.cs       # Thanh toán + Đặt hàng
│   ├── CompareController.cs        # So sánh SP (cookie-based, max 3)
│   ├── HomeController.cs           # Trang chủ, Static pages
│   ├── OrdersController.cs         # Redirect → Admin
│   ├── PaymentSimulatorController.cs # Giả lập ngân hàng
│   ├── ProductsController.cs       # CRUD SP + Gallery + Variant API
│   └── WishlistController.cs       # Yêu thích
├── Hubs/
│   └── AdminHub.cs                 # SignalR real-time notification
├── Models/                         # Public ViewModels
├── Services/
│   ├── DbCartService.cs            # Cart: DB (auth) + Session (anon)
│   └── SessionCartService.cs       # Cart: Session-only (unused)
├── ViewComponents/
│   └── CartViewComponent.cs        # Hiển thị icon giỏ hàng + count
├── Views/                          # Razor Views
├── wwwroot/
│   ├── css/site.css                # Stylesheet chính
│   ├── js/site.js                  # JavaScript chính
│   ├── lib/                        # Bootstrap, jQuery
│   ├── user-uploads/               # Ảnh upload (products/, banners/)
│   └── sent-emails/                # Email HTML (dev mode)
├── Program.cs                      # DI, Middleware, Seed, Routes
└── appsettings.json                # Config (Sqlite default)
```

---

## 🌐 Routes

| Pattern | Mô tả |
|---------|-------|
| `/{controller=Products}/{action=Index}/{id?}` | Route mặc định |
| `/Admin/{controller=Dashboard}/{action=Index}/{id?}` | Admin area |
| `/hubs/admin` | SignalR hub |
| `/Account/Login` | Đăng nhập |
| `/Account/Register` | Đăng ký |

---

## 📊 Seed Data mặc định

| Loại | Số lượng | Chi tiết |
|------|----------|----------|
| Categories | 4 | Over-ear, In-ear (TWS), Gaming, Sport |
| Products | 6 | Sony WH-1000XM5, AirPods Pro 2, Galaxy Buds2 Pro, Arctis Nova Pro, JBL Endurance Peak 3, Bose QC Ultra |
| Variants | 12 | 2 variant / sản phẩm (màu + tùy chọn) |
| Coupons | 3 | WELCOME10, VIP20, SALE15 |
| Banners | 3 | Flash Sale, Gaming Collection, Gold Membership |
| Roles | 3 | Admin, Manager, Customer |
| Users | 2 | admin@tainghe.vn (Admin), khach@tainghe.vn (Customer) |

---

## ⚙️ Cấu hình quan trọng

```
Database:         SQLite (dev canonical: TaiNgheVN.Web/TaiNgheVN.db; relative Data Source resolved from app content root, deploy via absolute ConnectionStrings__DefaultConnection)
Identity:         6 ký tự tối thiểu, yêu cầu chữ hoa/thường/số/ký tự đặc biệt
Lockout:          5 lần sai → khóa 5 phút
Cookie:           7 ngày, sliding expiration
Session:          30 phút timeout
Upload:           Max 5MB, chỉ JPG/PNG/GIF/WebP
Auto-migrate:     DB tự tạo/cập nhật khi khởi động
LowStock:         Ngưỡng tập trung StockService.LowStockThreshold = 5
```

---

## 🆕 Module mở rộng (Kho / Audit / Địa chỉ / Báo cáo / Semantic)

```
Product 1──* ProductVariant
   │ *          │ *
   │      StockLog(ProductId?, VariantId?, ChangeQty, Old→New, Type[Import/Sale/CancelReturn/Adjust], RefId)
   │              ↑ Checkout.DeductForSale / Cancel.ReturnOnCancel / PO.ImportFromPO / Adjust
PurchaseOrder(Draft/Completed/Cancelled) 1──* PurchaseOrderItem(ProductId, VariantId, Qty, CostPrice)
   └── Complete (Admin only) → +Stock + StockLog Import + AuditLog
AppUser 1──* UserAddress(Receiver/Phone/Province/District/Ward/Detail, IsDefault → FullAddress)
   └── Checkout.AddressId → snapshot Order.Shipping* (chống giả mạo UserId)
AuditLog(Time, User, Action, Entity, EntityId, OldJson/NewJson, Ip) ← Products/Edit, Orders/UpdateStatus, Inventory/*
GET /api/suggest?q="tai nghe chong on duoi 2tr" → TF-IDF offline (Name^3+Brand^2+Desc+Specs) + parse giá + synonym
Admin: /Admin/Inventory (log+PO), /Admin/Reports (doanh thu/tồn/công nợ + Excel/PDF), /Admin/AuditLogs (Admin only)
Phân quyền: Manager = Orders/Products/Inventory-view/Reports-view; Admin = +Users/Banners/Audit/PO-duyệt/Export
```
