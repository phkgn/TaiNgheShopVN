# 🎧 TaiNgheVN — E-Commerce Platform

> **Website thương mại điện tử chuyên tai nghe chính hãng**
> ASP.NET Core 8 MVC · Clean Architecture · EF Core 8 · SQLite · ASP.NET Identity

---

## 📑 Mục lục

1. [Tổng quan dự án](#1-tổng-quan-dự-án)
2. [Kiến trúc hệ thống](#2-kiến-trúc-hệ-thống)
3. [Cấu trúc thư mục](#3-cấu-trúc-thư-mục)
4. [Entity & Database Schema](#4-entity--database-schema)
5. [Use Case Diagrams](#5-use-case-diagrams)
6. [Flowcharts](#6-flowcharts)
7. [API / Route Map](#7-api--route-map)
8. [Tính năng chi tiết](#8-tính-năng-chi-tiết)
9. [Dependency Injection](#9-dependency-injection)
10. [Seed Data & Demo Accounts](#10-seed-data--demo-accounts)
11. [Hướng dẫn chạy dự án](#11-hướng-dẫn-chạy-dự-án)
12. [Công nghệ sử dụng](#12-công-nghệ-sử-dụng)

---

## 1. Tổng quan dự án

**TaiNgheVN** là website e-commerce đầy đủ tính năng, cho phép:

- **Khách vãng lai**: Xem sản phẩm, tìm kiếm, lọc, so sánh, thêm giỏ hàng
- **Khách hàng đã đăng ký**: Mua hàng, đánh giá, wishlist, coupon, tích điểm thành viên
- **Quản trị viên (Admin)**: Dashboard, quản lý sản phẩm/đơn hàng/users/categories/banners/reviews

| Thông tin    | Chi tiết                                    |
| ------------ | ------------------------------------------- |
| Framework    | .NET 8 / ASP.NET Core MVC                  |
| ORM          | Entity Framework Core 8                     |
| Database     | SQLite (dev) / SQL Server (prod-ready)      |
| Auth         | ASP.NET Core Identity                       |
| Port         | `http://localhost:5037`                     |
| Workspace    | `E:\TaiNgheShopVN`                         |

---

## 2. Kiến trúc hệ thống

### Clean Architecture 3 Layers

```
┌──────────────────────────────────────────────────────┐
│                   TaiNgheVN.Web                      │
│  (Controllers, Views, ViewModels, ViewComponents)    │
│  ASP.NET Core MVC · Razor Views · wwwroot            │
├──────────────────────────────────────────────────────┤
│              TaiNgheVN.Infrastructure                │
│  (EF Core DbContext, Repositories, Services)         │
│  Data Access · File Storage · Payment Gateway        │
├──────────────────────────────────────────────────────┤
│                  TaiNgheVN.Core                      │
│  (Entities, Interfaces, Models)                      │
│  Domain Logic · Zero dependencies                    │
└──────────────────────────────────────────────────────┘
```

**Dependency Flow**: Web → Infrastructure → Core

### Layer Responsibilities

| Layer              | Trách nhiệm                                                  |
| ------------------ | ------------------------------------------------------------- |
| **Core**           | Entity, Interface, Model — không phụ thuộc bất kỳ layer nào  |
| **Infrastructure** | DbContext, Repository implementations, File storage, Mock payment |
| **Web**            | Controllers, Views, DI registration, Middleware pipeline      |

---

## 3. Cấu trúc thư mục

```
TaiNgheShopVN/
├── TaiNgheVN.sln
├── PROJECT_CONTEXT.md
├── README.md
│
├── TaiNgheVN.Core/                          # Domain Layer
│   ├── Entities/
│   │   ├── AppUser.cs                       # IdentityUser + Membership
│   │   ├── Product.cs                       # Sản phẩm + Sale + Gallery
│   │   ├── Category.cs                      # Danh mục
│   │   ├── Order.cs                         # Đơn hàng + Enums
│   │   ├── OrderItem.cs                     # Chi tiết đơn hàng
│   │   ├── Review.cs                        # Đánh giá sản phẩm
│   │   ├── Banner.cs                        # Banner quảng cáo
│   │   ├── Coupon.cs                        # Mã giảm giá
│   │   ├── WishlistItem.cs                  # Danh sách yêu thích
│   │   ├── ProductImage.cs                  # Gallery ảnh sản phẩm
│   │   ├── Subscriber.cs                    # Đăng ký nhận tin
│   │   └── MembershipLevel.cs               # Enum + Helper thành viên
│   ├── Interfaces/
│   │   ├── IRepository.cs                   # Generic CRUD
│   │   ├── IProductRepository.cs            # Search/Filter/Sort/Pagination
│   │   ├── IOrderRepository.cs              # Order queries
│   │   ├── ICartService.cs                  # Session cart abstraction
│   │   ├── IFileStorageService.cs           # File upload abstraction
│   │   └── IPaymentGateway.cs               # Payment abstraction
│   └── Models/
│       ├── CartItem.cs                      # Cart session item
│       ├── FileUploadData.cs                # Framework-agnostic upload
│       └── PaymentResult.cs                 # Payment response
│
├── TaiNgheVN.Infrastructure/                # Data Access Layer
│   ├── Data/
│   │   └── AppDbContext.cs                  # EF Core DbContext + Seed Data
│   ├── Migrations/                          # EF Core Migrations
│   ├── Repositories/
│   │   ├── Repository.cs                    # Generic EF Core repository
│   │   ├── ProductRepository.cs             # Product search/filter/sort
│   │   └── OrderRepository.cs               # Order with includes
│   └── Services/
│       ├── LocalFileStorageService.cs        # Local disk file storage
│       └── MockPaymentService.cs             # Mock payment gateway
│
└── TaiNgheVN.Web/                           # Presentation Layer
    ├── Program.cs                           # DI + Middleware + Seed
    ├── appsettings.json                     # Connection string + config
    ├── Controllers/
    │   ├── HomeController.cs                # Trang chủ, Newsletter, Info pages
    │   ├── ProductsController.cs            # CRUD + Search + Review + Gallery
    │   ├── CartController.cs                # Giỏ hàng + Coupon
    │   ├── CheckoutController.cs            # Đặt hàng + Payment + Points
    │   ├── OrdersController.cs              # Danh sách đơn (Admin/Manager)
    │   ├── AccountController.cs             # Login/Register/Profile/MyOrders
    │   ├── WishlistController.cs            # Yêu thích (toggle/remove)
    │   └── CompareController.cs             # So sánh sản phẩm (cookie)
    ├── Areas/Admin/
    │   ├── Controllers/
    │   │   ├── DashboardController.cs       # Thống kê + Chart + Top sellers
    │   │   ├── OrdersController.cs          # Quản lý đơn + PrintInvoice
    │   │   ├── UsersController.cs           # Quản lý users + Roles + Lock
    │   │   ├── CategoriesController.cs      # CRUD danh mục
    │   │   ├── BannersController.cs         # CRUD banner + Toggle active
    │   │   └── ReviewsController.cs         # Duyệt/Ẩn/Xóa đánh giá
    │   ├── Models/
    │   │   ├── DashboardViewModel.cs        # Stats + Chart data
    │   │   ├── AdminOrderViewModel.cs       # Order list with pagination
    │   │   └── UserViewModel.cs             # User list + EditRole VMs
    │   └── Views/
    │       ├── Dashboard/Index.cshtml       # Dashboard + Charts (Chart.js)
    │       ├── Orders/
    │       │   ├── Index.cshtml             # Danh sách đơn + Filter + Pagination
    │       │   ├── Details.cshtml           # Chi tiết đơn + Update status
    │       │   └── PrintInvoice.cshtml      # Hoá đơn in A4
    │       ├── Users/
    │       │   ├── Index.cshtml             # Danh sách + Lock/Unlock
    │       │   └── EditRole.cshtml          # Phân quyền
    │       ├── Categories/
    │       │   ├── Index.cshtml
    │       │   ├── Create.cshtml
    │       │   └── Edit.cshtml
    │       ├── Banners/
    │       │   ├── Index.cshtml
    │       │   ├── Create.cshtml
    │       │   └── Edit.cshtml
    │       ├── Reviews/Index.cshtml         # Danh sách đánh giá
    │       └── Shared/_AdminLayout.cshtml   # Layout admin
    ├── Models/
    │   ├── HomeViewModel.cs                 # Banners + Categories + Sales
    │   ├── ProductListViewModel.cs          # Filter + Pagination
    │   ├── ProductDetailViewModel.cs        # Reviews + Gallery + Related
    │   ├── CheckoutViewModel.cs             # Cart + Discount + Shipping
    │   ├── LoginViewModel.cs
    │   ├── RegisterViewModel.cs
    │   ├── ProfileViewModel.cs              # Profile + Order history
    │   └── ErrorViewModel.cs
    ├── ViewComponents/
    │   └── CartViewComponent.cs             # Mini cart in navbar
    ├── Services/
    │   └── SessionCartService.cs            # ICartService → Session JSON
    ├── Views/
    │   ├── Home/
    │   │   ├── Index.cshtml                 # Banner carousel + Categories + Sale
    │   │   ├── About.cshtml
    │   │   ├── Faq.cshtml
    │   │   ├── ShippingPolicy.cshtml
    │   │   ├── ReturnPolicy.cshtml
    │   │   └── Privacy.cshtml
    │   ├── Products/
    │   │   ├── Index.cshtml                 # Grid + Filter sidebar + Pagination
    │   │   ├── Details.cshtml               # Gallery + Reviews + Related
    │   │   ├── Create.cshtml
    │   │   ├── Edit.cshtml
    │   │   └── Delete.cshtml
    │   ├── Cart/Index.cshtml                # Giỏ hàng + Coupon
    │   ├── Checkout/
    │   │   ├── Index.cshtml                 # Form thanh toán
    │   │   ├── Success.cshtml               # Đặt hàng thành công
    │   │   └── Confirmation.cshtml
    │   ├── Account/
    │   │   ├── Login.cshtml
    │   │   ├── Register.cshtml
    │   │   ├── Profile.cshtml               # Thông tin + Membership + History
    │   │   ├── MyOrders.cshtml
    │   │   ├── OrderDetails.cshtml
    │   │   └── AccessDenied.cshtml
    │   ├── Compare/Index.cshtml             # So sánh sản phẩm
    │   ├── Wishlist/Index.cshtml            # Danh sách yêu thích
    │   └── Shared/
    │       ├── _Layout.cshtml               # Main layout + Dark mode
    │       └── _ViewImports.cshtml
    └── wwwroot/
        ├── css/site.css                     # ~2000 lines design system
        ├── js/site.js                       # Dark mode + Toast + Interactions
        ├── favicon.ico
        ├── lib/                             # Bootstrap, jQuery, Chart.js
        └── user-uploads/                    # Uploaded images (products, banners)
```

---

## 4. Entity & Database Schema

### 4.1 Entity Relationship Diagram

```mermaid
erDiagram
    AppUser ||--o{ Order : "đặt hàng"
    AppUser ||--o{ Review : "đánh giá"
    AppUser ||--o{ WishlistItem : "yêu thích"
    Category ||--o{ Product : "chứa"
    Product ||--o{ OrderItem : "được mua"
    Product ||--o{ Review : "được đánh giá"
    Product ||--o{ WishlistItem : "được thích"
    Product ||--o{ ProductImage : "có ảnh"
    Order ||--|{ OrderItem : "gồm"

    AppUser {
        string Id PK
        string FullName
        string Email
        string Address
        string PhoneNumber
        int MembershipPoints
    }

    Category {
        int Id PK
        string Name
        string Description
        string ImageUrl
        int SortOrder
    }

    Product {
        int Id PK
        string Name
        decimal Price
        decimal SalePrice
        DateTime SaleEndDate
        string Brand
        string TechSpecsJson
        int Stock
        string ImageUrl
        int CategoryId FK
        string ConcurrencyStamp
        DateTime CreatedDate
    }

    Order {
        int Id PK
        DateTime OrderDate
        decimal Total
        decimal DiscountedTotal
        int DiscountPercent
        string CouponCode
        int CouponDiscountPercent
        int PointsEarned
        OrderStatus Status
        string ShippingName
        string ShippingAddress
        string ShippingPhone
        PaymentMethod PaymentMethod
        string UserId FK
    }

    OrderItem {
        int Id PK
        int OrderId FK
        int ProductId FK
        int Quantity
        decimal UnitPrice
    }

    Review {
        int Id PK
        string UserId FK
        int ProductId FK
        int Rating
        string Comment
        DateTime CreatedDate
        bool IsApproved
    }

    Banner {
        int Id PK
        string Title
        string Subtitle
        string ImageUrl
        string LinkUrl
        bool IsActive
        int SortOrder
        DateTime StartDate
        DateTime EndDate
    }

    Coupon {
        int Id PK
        string Code
        int DiscountPercent
        decimal MinOrderAmount
        int MaxUsage
        int TimesUsed
        DateTime ExpiryDate
        bool IsActive
    }

    WishlistItem {
        int Id PK
        string UserId FK
        int ProductId FK
        DateTime AddedDate
    }

    ProductImage {
        int Id PK
        int ProductId FK
        string ImageUrl
        int SortOrder
    }

    Subscriber {
        int Id PK
        string Email
        DateTime SubscribedDate
        bool IsActive
    }
```

### 4.2 Enums

| Enum             | Values                                                                     |
| ---------------- | -------------------------------------------------------------------------- |
| `OrderStatus`    | Pending(0), Confirmed(1), Processing(2), Shipped(3), Delivered(4), Cancelled(5) |
| `PaymentMethod`  | COD(0), BankTransfer(1)                                                    |
| `MembershipLevel`| Bronze(0), Silver(1), Gold(2)                                              |

### 4.3 Membership System

| Level  | Điểm cần      | Giảm giá | Badge Class       |
| ------ | -------------- | -------- | ----------------- |
| Đồng   | 0 – 999        | 0%       | membership-bronze |
| Bạc    | 1,000 – 4,999  | 5%       | membership-silver |
| Vàng   | 5,000+         | 10%      | membership-gold   |

> **Quy tắc tích điểm**: 1 điểm / 10,000 VND chi tiêu

### 4.4 Computed Properties (EF Core Ignore)

| Entity  | Property           | Logic                                                          |
| ------- | ------------------ | -------------------------------------------------------------- |
| Product | `CurrentPrice`     | `SalePrice` nếu đang sale, ngược lại `Price`                  |
| Product | `IsOnSale`         | `SalePrice != null && SaleEndDate > now && SalePrice < Price`  |
| AppUser | `MembershipLevel`  | Từ `MembershipPoints` qua `MembershipHelper`                  |
| AppUser | `DiscountPercent`  | Từ `MembershipLevel` (0/5/10%)                                |
| Coupon  | `IsValid`          | `IsActive && !expired && usage < max`                          |

---

## 5. Use Case Diagrams

### 5.1 Tổng quan Use Case — Toàn hệ thống

```mermaid
graph LR
    subgraph Actors
        Guest["👤 Khách vãng lai"]
        User["🔑 Khách hàng"]
        Admin["🛡️ Admin"]
    end

    subgraph "Trang chủ & Sản phẩm"
        UC1["Xem trang chủ"]
        UC2["Xem danh sách sản phẩm"]
        UC3["Tìm kiếm / Lọc / Sắp xếp"]
        UC4["Xem chi tiết sản phẩm"]
        UC5["So sánh sản phẩm"]
        UC6["Xem SP đã xem gần đây"]
    end

    subgraph "Giỏ hàng & Đặt hàng"
        UC7["Thêm vào giỏ hàng"]
        UC8["Quản lý giỏ hàng"]
        UC9["Áp dụng mã giảm giá"]
        UC10["Đặt hàng / Thanh toán"]
        UC11["Xem đơn hàng của tôi"]
    end

    subgraph "Tài khoản"
        UC12["Đăng ký"]
        UC13["Đăng nhập"]
        UC14["Cập nhật profile"]
        UC15["Xem hạng thành viên"]
    end

    subgraph "Tương tác sản phẩm"
        UC16["Đánh giá sản phẩm"]
        UC17["Yêu thích sản phẩm"]
        UC18["Đăng ký nhận tin"]
    end

    subgraph "Quản trị Admin"
        UC20["Xem Dashboard"]
        UC21["Quản lý sản phẩm CRUD"]
        UC22["Quản lý đơn hàng"]
        UC23["In hoá đơn"]
        UC24["Quản lý người dùng"]
        UC25["Phân quyền Role"]
        UC26["Khoá/Mở khoá tài khoản"]
        UC27["Quản lý danh mục"]
        UC28["Quản lý banner"]
        UC29["Quản lý đánh giá"]
    end

    Guest --> UC1 & UC2 & UC3 & UC4 & UC5 & UC6 & UC7 & UC8 & UC12 & UC13 & UC18

    User --> UC1 & UC2 & UC3 & UC4 & UC5 & UC6 & UC7 & UC8 & UC9
    User --> UC10 & UC11 & UC14 & UC15 & UC16 & UC17 & UC18

    Admin --> UC20 & UC21 & UC22 & UC23 & UC24 & UC25 & UC26 & UC27 & UC28 & UC29
```

### 5.2 Use Case — Khách hàng (Customer)

```mermaid
graph TB
    U["🔑 Khách hàng"]

    U --> Browse["Duyệt sản phẩm"]
    U --> Search["Tìm kiếm theo keyword,<br>category, brand, giá"]
    U --> Detail["Xem chi tiết +<br>Gallery + Reviews"]
    U --> Compare["So sánh tối đa<br>3 sản phẩm"]
    U --> Wishlist["Thêm / Xoá<br>yêu thích"]
    U --> Cart["Thêm vào<br>giỏ hàng"]
    U --> Coupon["Áp dụng mã<br>giảm giá"]
    U --> Checkout["Đặt hàng"]
    U --> Review["Viết đánh giá<br>(1-5 sao)"]
    U --> Profile["Cập nhật<br>thông tin cá nhân"]
    U --> Orders["Xem lịch sử<br>đơn hàng"]
    U --> Points["Xem hạng thành<br>viên + điểm"]

    Checkout --> V1["Kiểm tra tồn kho"]
    Checkout --> V2["Áp dụng giảm giá<br>thành viên"]
    Checkout --> V3["Tích điểm"]
    Checkout --> V4["Chọn COD /<br>Bank Transfer"]
```

### 5.3 Use Case — Admin

```mermaid
graph TB
    A["🛡️ Admin"]

    A --> Dash["Dashboard thống kê"]
    A --> Prod["Quản lý sản phẩm"]
    A --> Ord["Quản lý đơn hàng"]
    A --> Usr["Quản lý người dùng"]
    A --> Cat["Quản lý danh mục"]
    A --> Ban["Quản lý banner"]
    A --> Rev["Quản lý đánh giá"]

    Dash --> D1["Tổng doanh thu"]
    Dash --> D2["Biểu đồ doanh thu<br>30 ngày"]
    Dash --> D3["Top 5 bán chạy"]
    Dash --> D4["SP sắp hết hàng"]
    Dash --> D5["10 đơn hàng<br>gần nhất"]

    Prod --> P1["Thêm SP + Gallery"]
    Prod --> P2["Sửa sản phẩm"]
    Prod --> P3["Xoá sản phẩm"]
    Prod --> P4["Set giá sale +<br>countdown"]

    Ord --> O1["Lọc theo trạng thái"]
    Ord --> O2["Cập nhật trạng thái"]
    Ord --> O3["In hoá đơn A4"]

    Usr --> U1["Tìm kiếm user"]
    Usr --> U2["Phân quyền"]
    Usr --> U3["Khoá / Mở khoá"]
```

---

## 6. Flowcharts

### 6.1 Quy trình đặt hàng (Checkout Flow)

```mermaid
flowchart TD
    A["🛒 Khách xem giỏ hàng"] --> B{Giỏ hàng trống?}
    B -->|Có| C["Redirect → Trang sản phẩm"]
    B -->|Không| D{Đã đăng nhập?}
    D -->|Chưa| E["Redirect → Login"]
    D -->|Rồi| F["Hiển thị trang Checkout"]

    F --> F1["Auto-fill thông tin từ Profile"]
    F --> F2["Tính giảm giá thành viên"]
    F --> F3["Tính giảm giá Coupon từ Session"]
    F --> F4["GrandTotal = Subtotal<br>- MemberDiscount<br>- CouponDiscount"]

    F4 --> G["Khách nhập shipping info<br>+ chọn payment method"]
    G --> H{Validate form}
    H -->|Invalid| G
    H -->|Valid| I["Bắt đầu Transaction"]

    I --> J{Kiểm tra tồn kho<br>cho từng item}
    J -->|Hết hàng| K["Rollback +<br>Thông báo lỗi"]
    J -->|Đủ hàng| L["Trừ Stock"]

    L --> M["Tạo Order + OrderItems"]
    M --> N["Tích điểm thành viên<br>1 pt / 10,000 VND"]
    N --> O["Tăng coupon.TimesUsed"]
    O --> P["Commit Transaction"]

    P --> Q["Xoá giỏ hàng +<br>Session Coupon"]
    Q --> R["✅ Redirect →<br>Success Page"]
```

### 6.2 Quy trình đơn hàng (Order Status Flow)

```mermaid
stateDiagram-v2
    [*] --> Pending: Khách đặt hàng

    Pending --> Confirmed: Admin xác nhận
    Pending --> Cancelled: Admin huỷ

    Confirmed --> Processing: Bắt đầu xử lý
    Confirmed --> Cancelled: Admin huỷ

    Processing --> Shipped: Giao cho vận chuyển
    Processing --> Cancelled: Admin huỷ

    Shipped --> Delivered: Khách nhận hàng

    Cancelled --> [*]: Hoàn stock

    note right of Cancelled
        Khi huỷ đơn hàng,
        hệ thống tự động
        hoàn trả Stock
    end note
```

### 6.3 Quy trình đăng ký & đăng nhập

```mermaid
flowchart TD
    A["Khách truy cập"] --> B{Đã có tài khoản?}
    B -->|Chưa| C["Mở form Đăng ký"]
    B -->|Rồi| D["Mở form Đăng nhập"]

    C --> C1["Nhập: Họ tên, Email,<br>Mật khẩu, Địa chỉ"]
    C1 --> C2{Validate?}
    C2 -->|Fail| C1
    C2 -->|Pass| C3["Tạo AppUser<br>+ Gán role User<br>+ Points = 0"]
    C3 --> C4["Auto Login →<br>Redirect Products"]

    D --> D1["Nhập: Email,<br>Mật khẩu"]
    D1 --> D2{SignIn?}
    D2 -->|Sai 5 lần| D3["🔒 Khoá 5 phút"]
    D2 -->|Sai| D1
    D2 -->|Đúng| D4{Là Admin?}
    D4 -->|Không| D5["Redirect →<br>Products"]
    D4 -->|Có| D6["Redirect →<br>Admin Dashboard"]
```

### 6.4 Quy trình áp dụng Coupon

```mermaid
flowchart TD
    A["Khách nhập mã coupon"] --> B{Mã tồn tại?}
    B -->|Không| C["❌ Mã không tồn tại"]
    B -->|Có| D{IsActive?}
    D -->|Không| E["❌ Mã đã bị vô hiệu"]
    D -->|Có| F{Hết hạn?}
    F -->|Có| G["❌ Mã đã hết hạn"]
    F -->|Không| H{Hết lượt?}
    H -->|Có| I["❌ Mã đã hết lượt"]
    H -->|Không| J{Đủ MinOrderAmount?}
    J -->|Không| K["❌ Chưa đủ giá trị<br>tối thiểu"]
    J -->|Có| L["✅ Lưu coupon<br>vào Session<br>Hiển thị % giảm giá"]
```

### 6.5 Quy trình quản lý sản phẩm (Admin)

```mermaid
flowchart TD
    A["Admin mở Products"] --> B["Danh sách sản phẩm<br>+ Filter + Pagination"]
    B --> C{Hành động?}

    C -->|Thêm| D["Form Create"]
    D --> D1["Nhập: Tên, Giá, SalePrice,<br>Category, Brand, Stock,<br>TechSpecs, Image, Gallery"]
    D1 --> D2{Valid?}
    D2 -->|Không| D1
    D2 -->|Có| D3["Upload ảnh →<br>/user-uploads/products/"]
    D3 --> D4["Lưu Product +<br>Gallery Images"]

    C -->|Sửa| E["Form Edit"]
    E --> E1["Load dữ liệu +<br>ConcurrencyStamp"]
    E1 --> E2["Sửa các trường"]
    E2 --> E3{Concurrency<br>conflict?}
    E3 -->|Có| E4["⚠️ Cảnh báo conflict"]
    E3 -->|Không| E5["✅ Cập nhật<br>thành công"]

    C -->|Xoá| F{Có đơn hàng?}
    F -->|Có| F1["❌ Không thể xoá"]
    F -->|Không| F2["Xoá Product +<br>File ảnh"]
```

### 6.6 Quy trình tích điểm & nâng hạng thành viên

```mermaid
flowchart TD
    A["Đặt hàng thành công"] --> B["PointsEarned =<br>GrandTotal / 10,000"]
    B --> C["user.MembershipPoints<br>+= PointsEarned"]
    C --> D{Points >= 5000?}
    D -->|Có| E["🥇 Hạng Vàng<br>Giảm 10%"]
    D -->|Không| F{Points >= 1000?}
    F -->|Có| G["🥈 Hạng Bạc<br>Giảm 5%"]
    F -->|Không| H["🥉 Hạng Đồng<br>0%"]

    E --> I["Giảm giá tự động<br>ở đơn tiếp theo"]
    G --> I
    H --> I
```

### 6.7 Quy trình So sánh sản phẩm

```mermaid
flowchart TD
    A["Khách click So sánh<br>trên sản phẩm"] --> B["Đọc cookie<br>CompareProducts"]
    B --> C{Đã có SP này?}
    C -->|Có| D["Hiện thông báo<br>đã có"]
    C -->|Không| E{Đã đủ 3 SP?}
    E -->|Có| F["❌ Tối đa<br>3 sản phẩm"]
    E -->|Không| G["Thêm ID<br>vào cookie"]
    G --> H["Redirect về<br>trang trước"]

    H --> I["Mở trang So sánh"]
    I --> J["Hiển thị bảng:<br>Ảnh, Tên, Giá,<br>Brand, Specs"]
```

### 6.8 Quy trình File Upload

```mermaid
flowchart TD
    A["Nhận file từ form"] --> B{File null<br>hoặc empty?}
    B -->|Có| C["Throw ArgumentException"]
    B -->|Không| D{Size > 5MB?}
    D -->|Có| E["❌ File quá lớn"]
    D -->|Không| F{Extension hợp lệ?<br>jpg/jpeg/png/gif/webp}
    F -->|Không| G["❌ Loại file<br>không hỗ trợ"]
    F -->|Có| H["Tạo tên file GUID"]
    H --> I["Lưu vào<br>wwwroot/user-uploads/<br>folder/guid.ext"]
    I --> J["Return relative URL"]
```

---

## 7. API / Route Map

### 7.1 Public Routes (Không cần login)

| Method | Route                              | Controller         | Mô tả                       |
| ------ | ---------------------------------- | ------------------ | ---------------------------- |
| GET    | `/`                                | Products#Index     | Trang sản phẩm (default)    |
| GET    | `/Home`                            | Home#Index         | Trang chủ + Banners + Sale  |
| GET    | `/Products?keyword=&category=&...` | Products#Index     | Tìm kiếm + Lọc + Phân trang |
| GET    | `/Products/Details/{id}`           | Products#Details   | Chi tiết sản phẩm           |
| GET    | `/Products/RecentlyViewed`         | Products#RecentlyViewed | JSON sản phẩm đã xem    |
| GET    | `/Cart`                            | Cart#Index         | Giỏ hàng                    |
| POST   | `/Cart/Add`                        | Cart#Add           | Thêm SP vào giỏ             |
| POST   | `/Cart/Remove`                     | Cart#Remove        | Xoá khỏi giỏ               |
| POST   | `/Cart/UpdateQuantity`             | Cart#UpdateQuantity| Cập nhật số lượng           |
| POST   | `/Cart/Clear`                      | Cart#Clear         | Xoá toàn bộ giỏ            |
| POST   | `/Cart/ApplyCoupon`                | Cart#ApplyCoupon   | Áp dụng mã giảm giá        |
| POST   | `/Cart/RemoveCoupon`               | Cart#RemoveCoupon  | Huỷ mã giảm giá            |
| GET    | `/Compare`                         | Compare#Index      | Trang so sánh               |
| POST   | `/Compare/Add/{id}`                | Compare#Add        | Thêm vào so sánh            |
| POST   | `/Compare/Remove/{id}`             | Compare#Remove     | Xoá khỏi so sánh           |
| POST   | `/Compare/Clear`                   | Compare#Clear      | Xoá toàn bộ so sánh        |
| GET    | `/Account/Login`                   | Account#Login      | Form đăng nhập              |
| POST   | `/Account/Login`                   | Account#Login      | Xử lý đăng nhập            |
| GET    | `/Account/Register`                | Account#Register   | Form đăng ký                |
| POST   | `/Account/Register`                | Account#Register   | Xử lý đăng ký              |
| POST   | `/Home/Subscribe`                  | Home#Subscribe     | Đăng ký newsletter (form trang chủ, TempData Success/Error) |
| GET    | `/Home/About`                      | Home#About         | Giới thiệu                  |
| GET    | `/Home/Faq`                        | Home#Faq           | FAQ                          |
| GET    | `/Home/ShippingPolicy`             | Home#ShippingPolicy| Chính sách vận chuyển       |
| GET    | `/Home/ReturnPolicy`               | Home#ReturnPolicy  | Chính sách đổi trả          |

### 7.2 Authenticated Routes (Cần đăng nhập)

| Method | Route                          | Controller          | Mô tả                           |
| ------ | ------------------------------ | ------------------- | -------------------------------- |
| GET    | `/Checkout`                    | Checkout#Index      | Form thanh toán                  |
| POST   | `/Checkout/PlaceOrder`         | Checkout#PlaceOrder | Xử lý đặt hàng                  |
| GET    | `/Checkout/Success?orderId=`   | Checkout#Success    | Trang thành công                 |
| GET    | `/Account/Profile`             | Account#Profile     | Xem thông tin cá nhân           |
| POST   | `/Account/Profile`             | Account#Profile     | Cập nhật thông tin              |
| GET    | `/Account/MyOrders`            | Account#MyOrders    | Lịch sử đơn hàng               |
| GET    | `/Account/OrderDetails/{id}`   | Account#OrderDetails| Chi tiết 1 đơn hàng            |
| POST   | `/Account/Logout`              | Account#Logout      | Đăng xuất                        |
| GET    | `/Wishlist`                    | Wishlist#Index      | Danh sách yêu thích            |
| POST   | `/Wishlist/Toggle`             | Wishlist#Toggle     | Toggle yêu thích               |
| POST   | `/Wishlist/Remove`             | Wishlist#Remove     | Xoá khỏi yêu thích            |
| POST   | `/Products/AddReview`          | Products#AddReview  | Gửi đánh giá                   |
| GET    | `/Products/Create`             | Products#Create     | Form thêm sản phẩm             |
| POST   | `/Products/Create`             | Products#Create     | Xử lý thêm sản phẩm           |
| GET    | `/Products/Edit/{id}`          | Products#Edit       | Form sửa sản phẩm              |
| POST   | `/Products/Edit/{id}`          | Products#Edit       | Xử lý sửa sản phẩm            |
| GET    | `/Products/Delete/{id}`        | Products#Delete     | Xác nhận xoá                   |
| POST   | `/Products/Delete/{id}`        | Products#Delete     | Xử lý xoá sản phẩm            |

### 7.3 Admin Routes (Cần role Admin)

| Method | Route                              | Controller               | Mô tả                    |
| ------ | ---------------------------------- | ------------------------ | ------------------------- |
| GET    | `/Admin`                           | Dashboard#Index          | Dashboard thống kê        |
| GET    | `/Admin/Orders?page=&status=&q=`   | Admin/Orders#Index       | Danh sách đơn hàng       |
| GET    | `/Admin/Orders/Details/{id}`       | Admin/Orders#Details     | Chi tiết đơn              |
| POST   | `/Admin/Orders/UpdateStatus`       | Admin/Orders#UpdateStatus| Cập nhật trạng thái      |
| GET    | `/Admin/Orders/PrintInvoice/{id}`  | Admin/Orders#PrintInvoice| In hoá đơn A4            |
| GET    | `/Admin/Users?page=&q=`           | Admin/Users#Index        | Danh sách users           |
| GET    | `/Admin/Users/EditRole/{userId}`   | Admin/Users#EditRole     | Form phân quyền          |
| POST   | `/Admin/Users/EditRole`            | Admin/Users#EditRole     | Xử lý phân quyền        |
| POST   | `/Admin/Users/ToggleLock/{userId}` | Admin/Users#ToggleLock   | Khoá / Mở khoá          |
| GET    | `/Admin/Categories`                | Admin/Categories#Index   | Danh sách danh mục       |
| GET    | `/Admin/Categories/Create`         | Admin/Categories#Create  | Thêm danh mục            |
| POST   | `/Admin/Categories/Create`         | Admin/Categories#Create  | Xử lý thêm              |
| GET    | `/Admin/Categories/Edit/{id}`      | Admin/Categories#Edit    | Sửa danh mục             |
| POST   | `/Admin/Categories/Edit/{id}`      | Admin/Categories#Edit    | Xử lý sửa               |
| POST   | `/Admin/Categories/Delete/{id}`    | Admin/Categories#Delete  | Xoá danh mục             |
| GET    | `/Admin/Banners`                   | Admin/Banners#Index      | Danh sách banner         |
| GET    | `/Admin/Banners/Create`            | Admin/Banners#Create     | Thêm banner              |
| POST   | `/Admin/Banners/Create`            | Admin/Banners#Create     | Xử lý thêm              |
| GET    | `/Admin/Banners/Edit/{id}`         | Admin/Banners#Edit       | Sửa banner               |
| POST   | `/Admin/Banners/Edit/{id}`         | Admin/Banners#Edit       | Xử lý sửa               |
| POST   | `/Admin/Banners/Delete/{id}`       | Admin/Banners#Delete     | Xoá banner               |
| POST   | `/Admin/Banners/ToggleActive/{id}` | Admin/Banners#ToggleActive| Bật/tắt banner          |
| GET    | `/Admin/Reviews?search=&page=`     | Admin/Reviews#Index      | Danh sách đánh giá       |
| POST   | `/Admin/Reviews/ToggleApprove/{id}`| Admin/Reviews#ToggleApprove| Duyệt/Ẩn đánh giá     |
| POST   | `/Admin/Reviews/Delete/{id}`       | Admin/Reviews#Delete     | Xoá đánh giá             |

---

## 8. Tính năng chi tiết

### 8.1 Trang chủ (`Home/Index`)
- Banner carousel tự động (dữ liệu từ Banners table)
- Grid danh mục (Categories)
- Flash Sale + Countdown timer
- Sản phẩm nổi bật (in stock)
- Newsletter đăng ký email (section `#newsletter`, POST `/Home/Subscribe` + anti-forgery, Subscribers table, phản hồi qua TempData Success/Error)

### 8.2 Sản phẩm (`Products/Index`)
- **Tìm kiếm**: keyword (tên + brand)
- **Lọc**: category, brand, khoảng giá (min/max)
- **Sắp xếp**: giá tăng/giảm, tên, mới nhất, đang sale
- **Phân trang**: 12 sản phẩm/trang
- **Wishlist indicator**: trái tim cho sản phẩm đã thích (nếu logged in)

### 8.3 Chi tiết sản phẩm (`Products/Details`)
- Gallery ảnh (ProductImages)
- Thông số kỹ thuật (TechSpecsJson → parsed)
- Đánh giá + Rating (Reviews, trung bình sao, chỉ approved)
- Sản phẩm liên quan (cùng category, random 4)
- Sản phẩm đã xem gần đây (cookie-based, AJAX load)
- Badge sale + giá gạch ngang

### 8.4 Giỏ hàng (`Cart/Index`)
- Session-based (JSON serialization)
- Kiểm tra tồn kho trước khi thêm
- Coupon: validate active, expiry, usage, min amount
- Hiển thị subtotal + coupon discount

### 8.5 Checkout (`Checkout/Index`)
- Auto-fill shipping từ user profile
- Tính toán: Subtotal → Membership discount → Coupon discount → GrandTotal
- Transaction đảm bảo atomic: check stock → trừ stock → tạo order → tích điểm
- Re-check stock trong transaction (tránh race condition)

### 8.6 So sánh sản phẩm (`Compare/Index`)
- Tối đa 3 sản phẩm
- Cookie-based (JSON, 7 ngày)
- So sánh: Ảnh, Tên, Giá, Brand, tất cả TechSpecs keys

### 8.7 Wishlist (`Wishlist/Index`)
- Toggle add/remove
- Cần đăng nhập

### 8.8 Admin Dashboard
- **Quick stats**: Tổng doanh thu, đơn hàng, sản phẩm, khách hàng
- **Revenue chart**: 30 ngày (Chart.js)
- **Order status breakdown**: Pending, Confirmed, Processing, Shipped, Delivered, Cancelled
- **Top 5 bán chạy**: by quantity sold
- **Low stock**: Stock < 5
- **Recent 10 orders**

### 8.9 Admin Đơn hàng
- Filter by status + search (tên/SĐT/ID)
- Pagination (15/page)
- Status transition validation:
  ```
  Pending    → Confirmed | Cancelled
  Confirmed  → Processing | Cancelled
  Processing → Shipped | Cancelled
  Shipped    → Delivered
  ```
- Auto hoàn stock khi huỷ đơn
- In hoá đơn A4 (standalone page, print-ready CSS)

### 8.10 Admin Users
- Search by email/name
- Pagination (10/page)
- **Phân quyền**: gán/gỡ roles (Admin, Manager, Customer, User)
- **Lock/Unlock**: lockout 100 năm hoặc mở khoá

### 8.11 Concurrency Control
- Product có `ConcurrencyStamp` (GUID)
- Edit kiểm tra `DbUpdateConcurrencyException`
- Thông báo conflict nếu có người khác sửa cùng lúc

### 8.12 File Upload
- Local storage: `wwwroot/user-uploads/{folder}/{guid}.{ext}`
- Validate: max 5MB, chỉ jpg/jpeg/png/gif/webp
- Path traversal protection
- Auto delete old file khi update

### 8.13 UI/UX Features
- **Dark Mode**: toggle, lưu localStorage, CSS variables
- **Toast Notifications**: success/error/info từ TempData
- **Breadcrumbs**: trên tất cả trang
- **Responsive**: Bootstrap 5 grid
- **Skeleton Loading**: placeholder animation
- **Back-to-top button**

---

## 9. Dependency Injection

```csharp
// Database
services.AddDbContext<AppDbContext>(SQLite / SqlServer)

// Identity
services.AddIdentity<AppUser, IdentityRole>()

// Repositories
services.AddScoped<IProductRepository, ProductRepository>()
services.AddScoped<IOrderRepository, OrderRepository>()

// Services
services.AddScoped<IFileStorageService, LocalFileStorageService>()
services.AddScoped<IPaymentGateway, MockPaymentService>()
services.AddScoped<ICartService, SessionCartService>()

// Infrastructure
services.AddHttpContextAccessor()
services.AddSession(IdleTimeout: 30 min)
services.AddDistributedMemoryCache()
```

### Middleware Pipeline

```
UseHttpsRedirection → UseStaticFiles → UseRouting
→ UseAuthentication → UseAuthorization → UseSession
→ MapControllerRoute("areas") → MapControllerRoute("default")
```

---

## 10. Seed Data & Demo Accounts

### Accounts

| Email              | Password    | Role     | Membership | Points |
| ------------------ | ----------- | -------- | ---------- | ------ |
| admin@tainghe.vn   | Admin@123   | Admin    | Vàng       | 10,000 |
| khach@tainghe.vn   | User@123    | User     | Bạc        | 2,000  |

### Roles

| Role     | Quyền                                      |
| -------- | ------------------------------------------ |
| Admin    | Toàn quyền hệ thống + Admin Dashboard     |
| Manager  | Quản lý đơn hàng + Categories + Reviews    |
| Customer | Mua hàng (legacy role)                     |
| User     | Mua hàng (default cho đăng ký mới)        |

### Seed Products (6 sản phẩm)

| # | Tên                        | Category      | Brand        | Giá        | Sale         | Stock |
|---|----------------------------|---------------|--------------|------------|--------------|-------|
| 1 | Sony WH-1000XM5           | Over-ear      | Sony         | 7,490,000đ |              | 25    |
| 2 | AirPods Pro 2              | In-ear        | Apple        | 5,490,000đ |              | 50    |
| 3 | Galaxy Buds2 Pro           | In-ear        | Samsung      | 3,490,000đ |              | 35    |
| 4 | SteelSeries Arctis Nova Pro| Gaming        | SteelSeries  | 6,990,000đ | 5,990,000đ   | 15    |
| 5 | JBL Endurance Peak 3       | True Wireless | JBL          | 2,690,000đ |              | 40    |
| 6 | Bose QuietComfort Ultra    | Over-ear      | Bose         | 8,290,000đ |              | 20    |

### Seed Categories (4)

| ID | Tên           | Mô tả                                     |
|----|---------------|------------------------------------------- |
| 1  | Over-ear      | Tai nghe trùm đầu, cách âm cao cấp        |
| 2  | In-ear        | Tai nghe nhét tai, nhỏ gọn tiện lợi       |
| 3  | True Wireless | Tai nghe true wireless, không dây          |
| 4  | Gaming        | Tai nghe gaming chuyên dụng                |

### Seed Banners (3)
1. Flash Sale Mùa Hè — Giảm đến 30%
2. Tai Nghe Sony XM5 — Chống ồn hàng đầu
3. AirPods Pro 2 — USB-C, Adaptive Audio

### Seed Coupons (3)

| Code       | Giảm | Min Order    | Max Usage | Hạn              |
|------------|------|------------- |-----------|------------------|
| WELCOME10  | 10%  | 500,000đ     | 100       | 31/12/2026       |
| SALE20     | 20%  | 2,000,000đ   | 50        | 30/06/2026       |
| VIP30      | 30%  | 5,000,000đ   | 10        | 31/03/2026       |

---

## 11. Hướng dẫn chạy dự án

### Prerequisites
- .NET 8 SDK
- Visual Studio Code / Visual Studio 2022

### Chạy nhanh

```bash
cd E:\TaiNgheShopVN

# Build
dotnet build

# Chạy (auto migrate + seed data)
cd TaiNgheVN.Web
dotnet run --urls "http://localhost:5037"
```

### Database Commands

```bash
# Tạo migration mới
dotnet ef migrations add <Name> \
  --project TaiNgheVN.Infrastructure \
  --startup-project TaiNgheVN.Web

# Cập nhật database
dotnet ef database update \
  --project TaiNgheVN.Infrastructure \
  --startup-project TaiNgheVN.Web

# Reset database (xoá + tạo lại)
Remove-Item "TaiNgheVN.Web\TaiNgheVN.db*" -Force
Remove-Item "TaiNgheVN.Infrastructure\Migrations" -Recurse -Force
dotnet ef migrations add InitFull \
  --project TaiNgheVN.Infrastructure \
  --startup-project TaiNgheVN.Web
# App sẽ auto migrate khi chạy Development mode
```

### Connection String (`appsettings.json`)

```json
{
  "DatabaseProvider": "Sqlite",
  "ConnectionStrings": {
    "DefaultConnection": "Data Source=TaiNgheVN.db"
  }
}
```

- Dev/build: `Data Source=TaiNgheVN.db` tương đối được chuẩn hóa theo app content root → file canonical là `TaiNgheVN.Web/TaiNgheVN.db`, không phụ thuộc CWD (chạy từ repo root hay `TaiNgheVN.Web` đều cùng file). Startup log `[Database] SQLite Data Source: <absolute path>` để kiểm chứng.
- Deploy/Docker: đặt tuyệt đối qua env `ConnectionStrings__DefaultConnection` (ví dụ `Data Source=/app/data/TaiNgheVN.db`).
- Không dùng file `TaiNgheVN.db` ở repo root; nếu có bản cũ hãy xóa hoặc chuyển sang thư mục backup ngoài đường dẫn chạy.

---

## 12. Công nghệ sử dụng

| Thành phần    | Công nghệ                              |
| ------------- | --------------------------------------- |
| Backend       | ASP.NET Core 8 MVC                     |
| ORM           | Entity Framework Core 8                 |
| Database      | SQLite (dev) / SQL Server (prod-ready) |
| Auth          | ASP.NET Core Identity                   |
| Frontend      | Razor Views + Bootstrap 5              |
| Icons         | Bootstrap Icons                         |
| Charts        | Chart.js                                |
| Session       | In-memory distributed cache            |
| File Storage  | Local disk (wwwroot/user-uploads/)     |
| Payment       | Mock gateway (swappable via DI)        |
| CSS           | Custom design system (~2000 lines)      |
| Dark Mode     | CSS variables + localStorage           |

### SQLite-specific Workarounds
- `Random.Shared.Next()` thay cho `Guid.NewGuid()` (không translate được trong LINQ)
- `(double)p.Price` cast cho ORDER BY decimal columns
- Auto migrate on startup (`db.Database.Migrate()`)

---

> **Cập nhật lần cuối**: 08/02/2026
