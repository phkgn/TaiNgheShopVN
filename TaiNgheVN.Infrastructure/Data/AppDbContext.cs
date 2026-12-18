using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Infrastructure.Data;

public class AppDbContext : IdentityDbContext<AppUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Product> Products => Set<Product>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<OrderLog> OrderLogs => Set<OrderLog>();
    public DbSet<Coupon> Coupons => Set<Coupon>();
    public DbSet<WishlistItem> WishlistItems => Set<WishlistItem>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Review> Reviews => Set<Review>();
    public DbSet<ProductImage> ProductImages => Set<ProductImage>();
    public DbSet<Banner> Banners => Set<Banner>();
    public DbSet<Subscriber> Subscribers => Set<Subscriber>();
    public DbSet<UserCart> UserCarts => Set<UserCart>();
    public DbSet<UserCartItem> UserCartItems => Set<UserCartItem>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<StockLog> StockLogs => Set<StockLog>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderItem> PurchaseOrderItems => Set<PurchaseOrderItem>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<UserAddress> UserAddresses => Set<UserAddress>();
    public DbSet<ReturnRequest> ReturnRequests => Set<ReturnRequest>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PointTransaction> PointTransactions => Set<PointTransaction>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // Required for Identity tables

        // ---------- AppUser ----------
        modelBuilder.Entity<AppUser>(e =>
        {
            e.Property(u => u.FullName).IsRequired().HasMaxLength(100);
            e.Property(u => u.Address).HasMaxLength(300);
            e.Property(u => u.MembershipPoints).HasDefaultValue(0);
            e.Property(u => u.PointsDebt).HasDefaultValue(0);
            e.Ignore(u => u.MembershipLevel);
            e.Ignore(u => u.DiscountPercent);
        });

        // ---------- Category ----------
        modelBuilder.Entity<Category>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Name).IsRequired().HasMaxLength(Category.NameMaxLength);
            e.Property(c => c.Description).HasMaxLength(Category.DescriptionMaxLength);
        });

        // ---------- Product ----------
        modelBuilder.Entity<Product>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).IsRequired().HasMaxLength(Product.NameMaxLength);
            e.Property(p => p.Brand).HasMaxLength(Product.BrandMaxLength);
            e.Property(p => p.TechSpecsJson).HasColumnType("TEXT");
            e.Property(p => p.ImageUrl).HasMaxLength(Product.ImageUrlMaxLength);
            e.Property(p => p.ConcurrencyStamp)
             .IsConcurrencyToken()
             .HasMaxLength(36);
            e.Ignore(p => p.CurrentPrice);
            e.Ignore(p => p.IsOnSale);
            e.Ignore(p => p.DiscountPercentage);
            e.Ignore(p => p.MinVariantPrice);
            e.Ignore(p => p.MaxVariantPrice);
            e.Ignore(p => p.TotalVariantStock);
            e.Ignore(p => p.EffectiveStock);
            e.Ignore(p => p.DisplayPrice);

            e.HasOne(p => p.Category)
             .WithMany(c => c.Products)
             .HasForeignKey(p => p.CategoryId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        // ---------- Order ----------
        modelBuilder.Entity<Order>(e =>
        {
            e.HasKey(o => o.Id);
            e.Property(o => o.Status)
             .HasConversion<string>()
             .HasMaxLength(20);
            e.Property(o => o.PaymentMethod)
             .HasConversion<string>()
             .HasMaxLength(20);
            e.Property(o => o.PaymentStatus)
             .HasConversion<string>()
             .HasMaxLength(24)
             .HasDefaultValue(PaymentStatus.Unpaid);
            e.Property(o => o.ProviderTransactionId).HasMaxLength(100);
            e.Property(o => o.ProviderOrderId).HasMaxLength(100);
            e.HasIndex(o => o.ProviderTransactionId).IsUnique();
            e.HasIndex(o => o.ProviderOrderId).IsUnique();

            e.Property(o => o.ShippingName).HasMaxLength(100);
            e.Property(o => o.ShippingAddress).HasMaxLength(300);
            e.Property(o => o.ShippingPhone).HasMaxLength(20);
            // ISSUE-PRICING-001: server-validated shipping location + fee zone snapshot.
            e.Property(o => o.ShippingProvince).HasMaxLength(100);
            e.Property(o => o.ShippingDistrict).HasMaxLength(100);
            e.Property(o => o.ShippingZone).HasMaxLength(100);
            e.Property(o => o.ShippingEstimatedDays).HasMaxLength(50);

            e.Property(o => o.CouponCode).HasMaxLength(50);
            e.Property(o => o.IdempotencyKey).HasMaxLength(64);
            e.Property(o => o.RefundedAmount).HasDefaultValue(0L);
            e.HasIndex(o => new { o.UserId, o.IdempotencyKey }).IsUnique();
            // ISSUE-PAYMENT-007: bounded cleanup query filters Pending online orders by deadline.
            e.HasIndex(o => new { o.Status, o.PaymentExpiresAtUtc });

            e.HasOne(o => o.User)
             .WithMany(u => u.Orders)
             .HasForeignKey(o => o.UserId)
             .OnDelete(DeleteBehavior.SetNull);
        });

        // ---------- PaymentTransaction ----------
        modelBuilder.Entity<PaymentTransaction>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Provider).IsRequired().HasMaxLength(32);
            e.Property(t => t.ProviderOrderId).IsRequired().HasMaxLength(100);
            e.Property(t => t.RequestId).HasMaxLength(128);
            e.Property(t => t.Status)
             .HasConversion<string>()
             .HasMaxLength(20);
            e.Property(t => t.TransId).HasMaxLength(100);
            e.Property(t => t.PayUrl).HasMaxLength(1000);
            e.Property(t => t.QrCodeUrl).HasMaxLength(1000);
            e.Property(t => t.DeepLink).HasMaxLength(1000);
            e.Property(t => t.Note).HasMaxLength(500);
            e.HasIndex(t => t.ProviderOrderId).IsUnique();
            e.HasIndex(t => t.TransId);
            e.HasIndex(t => new { t.OrderId, t.Status });

            e.HasOne(t => t.Order)
             .WithMany()
             .HasForeignKey(t => t.OrderId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- OrderItem ----------
        modelBuilder.Entity<OrderItem>(e =>
        {
            e.HasKey(oi => oi.Id);

            e.HasOne(oi => oi.Order)
             .WithMany(o => o.OrderItems)
             .HasForeignKey(oi => oi.OrderId);

            e.HasOne(oi => oi.Product)
             .WithMany(p => p.OrderItems)
             .HasForeignKey(oi => oi.ProductId)
             .OnDelete(DeleteBehavior.Restrict);

            // ISSUE-DB-007: VariantId is nullable (null = base product). Restrict prevents deleting
            // a variant still referenced by an order line (and protects history/RMA/restock paths).
            e.HasOne<ProductVariant>()
             .WithMany()
             .HasForeignKey(oi => oi.VariantId)
             .OnDelete(DeleteBehavior.Restrict);

            e.Property(oi => oi.ReturnedQuantity).HasDefaultValue(0);
        });

        // ---------- OrderLog ----------
        modelBuilder.Entity<OrderLog>(e =>
        {
            e.HasKey(ol => ol.Id);

            e.HasOne(ol => ol.Order)
             .WithMany(o => o.OrderLogs)
             .HasForeignKey(ol => ol.OrderId)
             .OnDelete(DeleteBehavior.Cascade);

            e.Property(ol => ol.PerformedBy).HasMaxLength(OrderLog.PerformedByMaxLength);
            e.Property(ol => ol.Note).HasMaxLength(OrderLog.NoteMaxLength);
            e.Property(ol => ol.OldStatus)
             .HasConversion<string?>()
             .HasMaxLength(20);
            e.Property(ol => ol.NewStatus)
             .HasConversion<string>()
             .HasMaxLength(20);
        });

        // ---------- Coupon ----------
        modelBuilder.Entity<Coupon>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Code).IsRequired().HasMaxLength(Coupon.CodeMaxLength);
            e.HasIndex(c => c.Code).IsUnique();
            e.Ignore(c => c.IsValid);
        });

        // ---------- WishlistItem ----------
        modelBuilder.Entity<WishlistItem>(e =>
        {
            e.HasKey(w => w.Id);
            e.HasIndex(w => new { w.UserId, w.ProductId }).IsUnique();

            e.HasOne(w => w.User)
             .WithMany(u => u.WishlistItems)
             .HasForeignKey(w => w.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(w => w.Product)
             .WithMany(p => p.WishlistItems)
             .HasForeignKey(w => w.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- Review ----------
        modelBuilder.Entity<Review>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Comment).HasMaxLength(Review.CommentMaxLength);
            e.HasIndex(r => new { r.UserId, r.ProductId }).IsUnique();

            e.HasOne(r => r.User)
             .WithMany()
             .HasForeignKey(r => r.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(r => r.Product)
             .WithMany(p => p.Reviews)
             .HasForeignKey(r => r.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- ProductImage ----------
        modelBuilder.Entity<ProductImage>(e =>
        {
            e.HasKey(pi => pi.Id);
            e.HasOne(pi => pi.Product)
             .WithMany(p => p.Images)
             .HasForeignKey(pi => pi.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- Banner ----------
        modelBuilder.Entity<Banner>(e =>
        {
            e.HasKey(b => b.Id);
            e.Property(b => b.Title).IsRequired().HasMaxLength(Banner.TitleMaxLength);
            e.Property(b => b.Subtitle).HasMaxLength(Banner.SubtitleMaxLength);
            e.Property(b => b.LinkUrl).HasMaxLength(Banner.LinkUrlMaxLength);
        });

        // ---------- Subscriber ----------
        modelBuilder.Entity<Subscriber>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Email).IsRequired().HasMaxLength(Subscriber.EmailMaxLength);
            e.HasIndex(s => s.Email).IsUnique();
        });

        // ---------- ProductVariant ----------
        modelBuilder.Entity<ProductVariant>(e =>
        {
            e.HasKey(v => v.Id);
            e.Property(v => v.Color).IsRequired().HasMaxLength(50);
            e.Property(v => v.OptionName).IsRequired().HasMaxLength(100);
            e.Property(v => v.SKU).IsRequired().HasMaxLength(50);
            e.HasIndex(v => v.SKU).IsUnique();

            e.HasOne(v => v.Product)
             .WithMany(p => p.Variants)
             .HasForeignKey(v => v.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- UserCart ----------
        modelBuilder.Entity<UserCart>(e =>
        {
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.UserId).IsUnique(); // One cart per user
            e.HasOne(c => c.User)
             .WithMany()
             .HasForeignKey(c => c.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- UserCartItem ----------
        modelBuilder.Entity<UserCartItem>(e =>
        {
            e.HasKey(ci => ci.Id);
            e.HasIndex(ci => new { ci.UserCartId, ci.ProductId, ci.VariantId }).IsUnique();
            e.HasOne(ci => ci.UserCart)
             .WithMany(c => c.Items)
             .HasForeignKey(ci => ci.UserCartId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(ci => ci.Product)
             .WithMany()
             .HasForeignKey(ci => ci.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- StockLog ----------
        modelBuilder.Entity<StockLog>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.ProductId, s.CreatedAt });
            e.HasIndex(s => s.VariantId);
            e.Property(s => s.PerformedBy).HasMaxLength(StockLog.PerformedByMaxLength);
            e.Property(s => s.ReferenceId).HasMaxLength(StockLog.ReferenceIdMaxLength);
            e.Property(s => s.Note).HasMaxLength(StockLog.NoteMaxLength);
            e.Property(s => s.Type).HasConversion<string>().HasMaxLength(20);
            e.HasOne(s => s.Product).WithMany().HasForeignKey(s => s.ProductId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(s => s.Variant).WithMany().HasForeignKey(s => s.VariantId).OnDelete(DeleteBehavior.SetNull);
        });

        // ---------- PurchaseOrder ----------
        modelBuilder.Entity<PurchaseOrder>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.SupplierName).IsRequired().HasMaxLength(PurchaseOrder.SupplierNameMaxLength);
            e.Property(p => p.Note).HasMaxLength(PurchaseOrder.NoteMaxLength);
            e.Property(p => p.CreatedBy).HasMaxLength(PurchaseOrder.CreatedByMaxLength);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        });
        modelBuilder.Entity<PurchaseOrderItem>(e =>
        {
            e.HasKey(i => i.Id);
            e.HasOne(i => i.PurchaseOrder).WithMany(p => p.Items).HasForeignKey(i => i.PurchaseOrderId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(i => i.Product).WithMany().HasForeignKey(i => i.ProductId).OnDelete(DeleteBehavior.Restrict);
            // ISSUE-DB-007: variant reference must be a real ProductVariant; Restrict blocks deleting
            // a variant that is still on a purchase order line.
            e.HasOne<ProductVariant>().WithMany().HasForeignKey(i => i.VariantId).OnDelete(DeleteBehavior.Restrict);
            e.Property(i => i.Note).HasMaxLength(PurchaseOrderItem.NoteMaxLength);
        });

        // ---------- AuditLog ----------
        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasKey(a => a.Id);
            e.HasIndex(a => new { a.EntityName, a.EntityId });
            e.HasIndex(a => a.Timestamp);
            e.Property(a => a.UserName).HasMaxLength(AuditLog.UserNameMaxLength);
            e.Property(a => a.Action).HasMaxLength(AuditLog.ActionMaxLength);
            e.Property(a => a.EntityName).HasMaxLength(AuditLog.EntityNameMaxLength);
            e.Property(a => a.EntityId).HasMaxLength(AuditLog.EntityIdMaxLength);
        });

        // ---------- UserAddress ----------
        modelBuilder.Entity<UserAddress>(e =>
        {
            e.HasKey(a => a.Id);
            e.HasIndex(a => a.UserId);
            // ISSUE-DB-015: at most one default address per user enforced by the DB itself
            // (SQLite filtered unique index). Regular UserId lookups still use IX_UserAddresses_UserId.
            e.HasIndex(a => a.UserId, "UX_UserAddresses_UserId_Default")
                .IsUnique()
                .HasFilter("\"IsDefault\" = 1");
            e.Property(a => a.ReceiverName).IsRequired().HasMaxLength(UserAddress.ReceiverNameMaxLength);
            e.Property(a => a.Phone).IsRequired().HasMaxLength(UserAddress.PhoneMaxLength);
            e.Property(a => a.Detail).IsRequired().HasMaxLength(UserAddress.DetailMaxLength);
            e.HasOne(a => a.User).WithMany(u => u.Addresses).HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- ReturnRequest (RMA) ----------
        modelBuilder.Entity<ReturnRequest>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.OrderId);
            e.HasIndex(r => r.UserId);
            e.HasIndex(r => new { r.UserId, r.IdempotencyKey }).IsUnique();
            e.Property(r => r.Reason).IsRequired().HasMaxLength(ReturnRequest.ReasonMaxLength);
            e.Property(r => r.IdempotencyKey).HasMaxLength(64);
            e.Property(r => r.AdminNote).HasMaxLength(ReturnRequest.AdminNoteMaxLength);
            e.Property(r => r.PointsRevoked).HasDefaultValue(0);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            e.HasOne(r => r.Order).WithMany().HasForeignKey(r => r.OrderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- PointTransaction (membership points ledger) ----------
        modelBuilder.Entity<PointTransaction>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(t => t.Reference).IsRequired().HasMaxLength(PointTransaction.ReferenceMaxLength);
            e.HasIndex(t => t.Reference).IsUnique();
            e.HasIndex(t => new { t.UserId, t.CreatedAt });
            e.HasIndex(t => t.OrderId);
            e.HasIndex(t => t.ReturnRequestId);
            e.Property(t => t.Note).HasMaxLength(PointTransaction.NoteMaxLength);
            e.Property(t => t.PerformedBy).HasMaxLength(PointTransaction.PerformedByMaxLength);

            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.Order).WithMany().HasForeignKey(t => t.OrderId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.ReturnRequest).WithMany().HasForeignKey(t => t.ReturnRequestId).OnDelete(DeleteBehavior.SetNull);
        });

        // ---------- ChatMessage ----------
        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.HasKey(m => m.Id);
            e.HasIndex(m => m.RoomId);
            e.HasIndex(m => m.SenderId);
            e.Property(m => m.RoomId).IsRequired().HasMaxLength(ChatMessage.RoomIdMaxLength);
            e.Property(m => m.SenderId).IsRequired();
            e.Property(m => m.SenderName).HasMaxLength(ChatMessage.SenderNameMaxLength);
            e.Property(m => m.Message).IsRequired().HasMaxLength(ChatMessage.MessageMaxLength);

            // ISSUE-MSG-011: both references must be real users; room history and messages
            // sent by a deleted account cascade with the user. SenderName remains a snapshot
            // for the rows that still exist.
            e.HasOne<AppUser>()
                .WithMany()
                .HasForeignKey(m => m.RoomId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>()
                .WithMany()
                .HasForeignKey(m => m.SenderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ========== SEED DATA ==========

        // Seed Categories
        modelBuilder.Entity<Category>().HasData(
            new Category { Id = 1, Name = "Over-ear", Description = "Tai nghe trùm đầu, âm thanh rộng, thoải mái đeo lâu.", SortOrder = 1 },
            new Category { Id = 2, Name = "In-ear (TWS)", Description = "Tai nghe true wireless nhỏ gọn, tiện lợi di chuyển.", SortOrder = 2 },
            new Category { Id = 3, Name = "Gaming", Description = "Tai nghe gaming với mic chống ồn, âm thanh vòm.", SortOrder = 3 },
            new Category { Id = 4, Name = "Sport", Description = "Tai nghe thể thao chống nước, ôm khít tai.", SortOrder = 4 }
        );

        // Seed Products. HasData is part of the EF model, so every value MUST be
        // deterministic: do not rely on Product's runtime defaults (Guid.NewGuid /
        // DateTime.UtcNow) here, otherwise every model build produces different seed
        // data and each new migration emits UpdateData that overwrites real rows.
        // Values below match the persisted migration snapshot exactly.
        modelBuilder.Entity<Product>().HasData(
            new Product
            {
                Id = 1,
                Name = "Sony WH-1000XM5",
                Brand = "Sony",
                Price = 8_490_000,
                Stock = 35,
                CategoryId = 1,
                ConcurrencyStamp = "a1ff3239-9365-462c-931f-fb1a6ec9aca1",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4353),
                TechSpecsJson = """{"Driver":"Dynamic 30mm","Impedance":"48 Ohm","Sensitivity":"102dB","Frequency":"4Hz - 40kHz","Connection":"Bluetooth 5.2 / 3.5mm","ANC":"Có (Auto NC Optimizer)","Battery":"30 giờ (ANC bật)","Weight":"250g","Type":"Over-ear"}"""
            },
            new Product
            {
                Id = 2,
                Name = "Apple AirPods Pro 2",
                Brand = "Apple",
                Price = 6_190_000,
                SalePrice = 5_490_000,
                SaleEndDate = new DateTime(2026, 12, 31),
                Stock = 40,
                CategoryId = 2,
                ConcurrencyStamp = "ab2ab781-bf14-400d-a349-149dcdb0a7f4",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4371),
                TechSpecsJson = """{"Driver":"Apple H2 Custom","Impedance":"N/A","Sensitivity":"N/A","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Có (Adaptive Transparency)","Battery":"6 giờ (30 giờ với case)","Weight":"5.3g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            new Product
            {
                Id = 3,
                Name = "Samsung Galaxy Buds2 Pro",
                Brand = "Samsung",
                Price = 4_490_000,
                Stock = 30,
                CategoryId = 2,
                ConcurrencyStamp = "f13dff63-6ccc-4480-afcf-987ac6c29bb7",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4386),
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Impedance":"32 Ohm","Sensitivity":"105dB","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Có (Intelligent ANC)","Battery":"5 giờ (18 giờ với case)","Weight":"5.5g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            new Product
            {
                Id = 4,
                Name = "SteelSeries Arctis Nova Pro",
                Brand = "SteelSeries",
                Price = 7_990_000,
                SalePrice = 6_990_000,
                SaleEndDate = new DateTime(2026, 6, 30),
                Stock = 15,
                CategoryId = 3,
                ConcurrencyStamp = "fd70006d-a344-4517-b13f-13e3384a67ae",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4389),
                TechSpecsJson = """{"Driver":"Planar Magnetic 40mm","Impedance":"36 Ohm","Sensitivity":"93dB","Frequency":"10Hz - 40kHz","Connection":"2.4GHz / Bluetooth / 3.5mm","ANC":"Có (4 mic ANC)","Battery":"22 giờ","Weight":"338g","Type":"Over-ear Gaming"}"""
            },
            new Product
            {
                Id = 5,
                Name = "JBL Endurance Peak 3",
                Brand = "JBL",
                Price = 2_990_000,
                Stock = 50,
                CategoryId = 4,
                ConcurrencyStamp = "ab4b10e3-9fd3-46ee-aaae-5daa9977da55",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4393),
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Impedance":"16 Ohm","Sensitivity":"99dB","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Không","Battery":"10 giờ (50 giờ với case)","Weight":"6.2g mỗi bên","Type":"In-ear Sport","WaterResistance":"IP68"}"""
            },
            new Product
            {
                Id = 6,
                Name = "Bose QuietComfort Ultra",
                Brand = "Bose",
                Price = 9_290_000,
                Stock = 20,
                CategoryId = 1,
                ConcurrencyStamp = "944209b5-3997-40ac-aaf5-c37d275a8c57",
                CreatedDate = new DateTime(2026, 12, 17, 3, 3, 59, 591, DateTimeKind.Utc).AddTicks(4396),
                TechSpecsJson = """{"Driver":"TriPort 35mm","Impedance":"N/A","Sensitivity":"N/A","Frequency":"N/A","Connection":"Bluetooth 5.3 / 3.5mm","ANC":"Có (CustomTune)","Battery":"24 giờ","Weight":"250g","Type":"Over-ear"}"""
            }
        );

        // Seed ProductVariants (default variant for each product).
        // PriceType is explicit: ProductVariant's runtime default is "base", while the
        // already-persisted seed rows and snapshot are "fixed". Leaving it implicit makes
        // EF emit UpdateData for all 12 variants on the next migration, overwriting any
        // admin customization of those rows.
        modelBuilder.Entity<ProductVariant>().HasData(
            new ProductVariant { Id = 1, ProductId = 1, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 8_490_000, Stock = 25, SKU = "SONY-XM5-BLK" },
            new ProductVariant { Id = 2, ProductId = 1, Color = "Bạc", OptionName = "Mặc định", PriceType = "fixed", Price = 8_490_000, Stock = 10, SKU = "SONY-XM5-SLV" },
            new ProductVariant { Id = 3, ProductId = 2, Color = "Trắng", OptionName = "Mặc định", PriceType = "fixed", Price = 6_190_000, Stock = 20, SKU = "APP-AIRPOD2-WHT" },
            new ProductVariant { Id = 4, ProductId = 2, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 5_490_000, Stock = 20, SKU = "APP-AIRPOD2-BLK" },
            new ProductVariant { Id = 5, ProductId = 3, Color = "Tím", OptionName = "Mặc định", PriceType = "fixed", Price = 4_490_000, Stock = 15, SKU = "SAM-BUDS2P-PRP" },
            new ProductVariant { Id = 6, ProductId = 3, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 4_490_000, Stock = 15, SKU = "SAM-BUDS2P-BLK" },
            new ProductVariant { Id = 7, ProductId = 4, Color = "Đen", OptionName = "Có Mic - 3.5mm", PriceType = "fixed", Price = 7_990_000, Stock = 8, SKU = "STL-NOVA-MIC35" },
            new ProductVariant { Id = 8, ProductId = 4, Color = "Đen", OptionName = "Có Mic - USB-C", PriceType = "fixed", Price = 8_490_000, Stock = 7, SKU = "STL-NOVA-MICUSB" },
            new ProductVariant { Id = 9, ProductId = 5, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 2_990_000, Stock = 30, SKU = "JBL-PEAK3-BLK" },
            new ProductVariant { Id = 10, ProductId = 5, Color = "Xanh", OptionName = "Mặc định", PriceType = "fixed", Price = 2_990_000, Stock = 20, SKU = "JBL-PEAK3-BLU" },
            new ProductVariant { Id = 11, ProductId = 6, Color = "Đen", OptionName = "Mặc định", PriceType = "fixed", Price = 9_290_000, Stock = 12, SKU = "BOSE-QCU-BLK" },
            new ProductVariant { Id = 12, ProductId = 6, Color = "Trắng", OptionName = "Mặc định", PriceType = "fixed", Price = 9_290_000, Stock = 8, SKU = "BOSE-QCU-WHT" }
        );

        // Seed Coupons
        modelBuilder.Entity<Coupon>().HasData(
            new Coupon { Id = 1, Code = "WELCOME10", DiscountPercent = 10, MinOrderAmount = 0, MaxUsage = 0, IsActive = true },
            new Coupon { Id = 2, Code = "VIP20", DiscountPercent = 20, MinOrderAmount = 5_000_000, MaxUsage = 50, IsActive = true },
            new Coupon { Id = 3, Code = "SALE15", DiscountPercent = 15, MinOrderAmount = 3_000_000, MaxUsage = 100, IsActive = true }
        );

        // Seed Banners
        modelBuilder.Entity<Banner>().HasData(
            new Banner { Id = 1, Title = "Flash Sale Mùa Hè", Subtitle = "Giảm đến 30% tai nghe cao cấp", LinkUrl = "/Products?sort=sale", IsActive = true, SortOrder = 1 },
            new Banner { Id = 2, Title = "Bộ Sưu Tập Gaming", Subtitle = "Tai nghe gaming đỉnh cao cho game thủ", LinkUrl = "/Products?category=3", IsActive = true, SortOrder = 2 },
            new Banner { Id = 3, Title = "Thành Viên Vàng", Subtitle = "Đăng ký ngay, nhận ưu đãi 10% mọi đơn hàng", LinkUrl = "/Account/Register", IsActive = true, SortOrder = 3 }
        );
    }
}
