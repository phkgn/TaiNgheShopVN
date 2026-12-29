using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Infrastructure.Data;

public class AppDbContext : IdentityDbContext<AppUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    /// <summary>
    /// Provider-neutral constructor used by provider-specific derived contexts
    /// (for example <see cref="SqlServerAppDbContext"/>).
    /// </summary>
    protected AppDbContext(DbContextOptions options) : base(options) { }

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
    public DbSet<ReturnRequestItem> ReturnRequestItems => Set<ReturnRequestItem>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PointTransaction> PointTransactions => Set<PointTransaction>();
    public DbSet<VectorSyncOutbox> VectorSyncOutbox => Set<VectorSyncOutbox>();
    public DbSet<VectorSyncCheckpoint> VectorSyncCheckpoints => Set<VectorSyncCheckpoint>();
    public DbSet<EmailOutboxMessage> EmailOutbox => Set<EmailOutboxMessage>();
    public DbSet<AiChatMessage> AiChatMessages => Set<AiChatMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // Required for Identity tables

        // Provider-specific query/schema fragments must stay valid on both SQLite and SQL Server.
        // SQLite keeps its original model exactly (quotes with ", NOCASE collation, TEXT column types,
        // all Cascade delete behaviors); SQL Server uses [brackets], database-default string types
        // and removes secondary cascade branches that SQL Server rejects with error 1785.
        var isSqlite = Database.IsSqlite();
        var isSqlServer = Database.IsSqlServer();
        if (!isSqlite && !isSqlServer)
        {
            throw new InvalidOperationException(
                $"Unsupported database provider '{Database.ProviderName}'. AppDbContext supports SQLite and SQL Server only.");
        }

        // Quote identifiers for raw SQL fragments (check constraints and filtered index predicates).
        string Col(string column) => isSqlite ? $"\"{column}\"" : $"[{column}]";

        // ---------- AppUser ----------
        modelBuilder.Entity<AppUser>(e =>
        {
            e.ToTable("AspNetUsers", t =>
            {
                t.HasCheckConstraint("CK_AspNetUsers_Points_NonNegative", $"{Col("MembershipPoints")} >= 0 AND {Col("PointsDebt")} >= 0");
            });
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
            e.ToTable("Products", t =>
            {
                t.HasCheckConstraint("CK_Products_Price_NonNegative", $"{Col("Price")} >= 0");
                t.HasCheckConstraint("CK_Products_Stock_NonNegative", $"{Col("Stock")} >= 0");
            });
            e.Property(p => p.Name).IsRequired().HasMaxLength(Product.NameMaxLength);
            e.Property(p => p.Brand).HasMaxLength(Product.BrandMaxLength);
            // SQLite stores unbounded strings as TEXT explicitly; SQL Server uses its default nvarchar(max).
            if (isSqlite)
                e.Property(p => p.TechSpecsJson).HasColumnType("TEXT");
            e.Property(p => p.ImageUrl).HasMaxLength(Product.ImageUrlMaxLength);
            e.Property(p => p.IsActive).HasDefaultValue(true);
            e.Property(p => p.ConcurrencyStamp)
             .IsConcurrencyToken()
             .HasMaxLength(36);
            e.HasIndex(p => p.Brand);
            e.HasIndex(p => p.CreatedDate);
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
            var providerTransactionIndex = e.HasIndex(o => o.ProviderTransactionId).IsUnique();
            var providerOrderIndex = e.HasIndex(o => o.ProviderOrderId).IsUnique();
            if (isSqlServer)
            {
                // SQL Server unique indexes treat NULL as a value (SQLite treats NULLs as distinct),
                // so nullable unique columns/keys must be filtered to preserve "unique only when present".
                providerTransactionIndex.HasFilter($"{Col("ProviderTransactionId")} IS NOT NULL");
                providerOrderIndex.HasFilter($"{Col("ProviderOrderId")} IS NOT NULL");
            }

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
            var orderIdempotencyIndex = e.HasIndex(o => new { o.UserId, o.IdempotencyKey }).IsUnique();
            if (isSqlServer)
            {
                orderIdempotencyIndex.HasFilter(
                    $"{Col("UserId")} IS NOT NULL AND {Col("IdempotencyKey")} IS NOT NULL");
            }
            // ISSUE-PAYMENT-007: bounded cleanup query filters Pending online orders by deadline.
            e.HasIndex(o => new { o.Status, o.PaymentExpiresAtUtc });
            e.HasIndex(o => o.OrderDate);
            e.HasIndex(o => new { o.Status, o.OrderDate });
            e.HasIndex(o => new { o.UserId, o.OrderDate });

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
            e.ToTable("OrderItems", t =>
            {
                t.HasCheckConstraint("CK_OrderItems_Quantity_Positive", $"{Col("Quantity")} > 0");
                t.HasCheckConstraint("CK_OrderItems_ReturnedQuantity_Range", $"{Col("ReturnedQuantity")} >= 0 AND {Col("ReturnedQuantity")} <= {Col("Quantity")}");
            });

            e.Property(oi => oi.ProductName)
             .IsRequired()
             .HasMaxLength(OrderItem.ProductNameMaxLength)
             .HasDefaultValue(string.Empty);
            e.Property(oi => oi.Sku).HasMaxLength(OrderItem.SkuMaxLength);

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
            var code = e.Property(c => c.Code).IsRequired().HasMaxLength(Coupon.CodeMaxLength);
            if (isSqlite)
                code.UseCollation("NOCASE");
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
            e.ToTable("Reviews", t =>
            {
                t.HasCheckConstraint("CK_Reviews_Rating_Range", $"{Col("Rating")} >= 1 AND {Col("Rating")} <= 5");
            });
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
            var email = e.Property(s => s.Email).IsRequired().HasMaxLength(Subscriber.EmailMaxLength);
            if (isSqlite)
                email.UseCollation("NOCASE");
            e.HasIndex(s => s.Email).IsUnique();
        });

        // ---------- ProductVariant ----------
        modelBuilder.Entity<ProductVariant>(e =>
        {
            e.HasKey(v => v.Id);
            e.ToTable("ProductVariants", t =>
            {
                t.HasCheckConstraint("CK_ProductVariants_Price_NonNegative", $"{Col("Price")} >= 0");
                t.HasCheckConstraint("CK_ProductVariants_Stock_NonNegative", $"{Col("Stock")} >= 0");
            });
            e.Property(v => v.Color).IsRequired().HasMaxLength(50);
            e.Property(v => v.OptionName).IsRequired().HasMaxLength(100);
            var sku = e.Property(v => v.SKU).IsRequired().HasMaxLength(50);
            if (isSqlite)
                sku.UseCollation("NOCASE");
            e.Property(v => v.IsActive).HasDefaultValue(true);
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
            // Filtered unique indexes enforce uniqueness for both base products (VariantId IS NULL)
            // and variant items (VariantId IS NOT NULL) where NULL != NULL (SQLite).
            // SQL Server supports filtered indexes as well; its identifiers are bracket-quoted.
            e.HasIndex(ci => new { ci.UserCartId, ci.ProductId }, "UX_UserCartItems_Cart_Product_NoVariant")
             .IsUnique()
             .HasFilter($"{Col("VariantId")} IS NULL");
            e.HasIndex(ci => new { ci.UserCartId, ci.ProductId, ci.VariantId }, "UX_UserCartItems_Cart_Product_Variant")
             .IsUnique()
             .HasFilter($"{Col("VariantId")} IS NOT NULL");
            e.HasOne(ci => ci.UserCart)
             .WithMany(c => c.Items)
             .HasForeignKey(ci => ci.UserCartId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(ci => ci.Product)
             .WithMany()
             .HasForeignKey(ci => ci.ProductId)
             .OnDelete(DeleteBehavior.Cascade);
            // SQL Server error 1785: Product -> UserCartItem (Cascade) and
            // Product -> ProductVariant -> UserCartItem would be two cascade paths to the same table.
            // Keep the direct Product ownership cascade and demote the variant branch to NO ACTION.
            e.HasOne(ci => ci.Variant)
             .WithMany()
             .HasForeignKey(ci => ci.VariantId)
             .OnDelete(isSqlite ? DeleteBehavior.Cascade : DeleteBehavior.NoAction);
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
            // SQL Server error 1785: Product -> StockLog (SET NULL) and
            // Product -> ProductVariant (Cascade) -> StockLog (SET NULL) are two cascading paths
            // from Product to StockLog. Keep the primary Product reference nullable-on-delete and
            // demote the variant reference to NO ACTION (history row keeps ProductId).
            e.HasOne(s => s.Variant).WithMany().HasForeignKey(s => s.VariantId)
             .OnDelete(isSqlite ? DeleteBehavior.SetNull : DeleteBehavior.NoAction);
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
                .HasFilter($"{Col("IsDefault")} = 1");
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
            var returnIdempotencyIndex = e.HasIndex(r => new { r.UserId, r.IdempotencyKey }).IsUnique();
            if (isSqlServer)
            {
                // SQL Server unique indexes treat NULL as equal; keep SQLite's "multiple NULL keys allowed".
                returnIdempotencyIndex.HasFilter($"{Col("IdempotencyKey")} IS NOT NULL");
            }
            e.Property(r => r.Reason).IsRequired().HasMaxLength(ReturnRequest.ReasonMaxLength);
            e.Property(r => r.IdempotencyKey).HasMaxLength(64);
            e.Property(r => r.AdminNote).HasMaxLength(ReturnRequest.AdminNoteMaxLength);
            e.Property(r => r.RefundMethod).HasMaxLength(ReturnRequest.RefundMethodMaxLength);
            e.Property(r => r.RefundTransactionRef).HasMaxLength(ReturnRequest.RefundTransactionRefMaxLength);
            e.Property(r => r.CompletedBy).HasMaxLength(ReturnRequest.CompletedByMaxLength);
            e.Property(r => r.PointsRevoked).HasDefaultValue(0);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            e.HasOne(r => r.Order).WithMany().HasForeignKey(r => r.OrderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        // ---------- ReturnRequestItem ----------
        modelBuilder.Entity<ReturnRequestItem>(e =>
        {
            e.HasKey(ri => ri.Id);
            e.ToTable("ReturnRequestItems", t =>
            {
                t.HasCheckConstraint("CK_ReturnRequestItems_Quantity_Positive", $"{Col("Quantity")} > 0");
            });
            e.HasIndex(ri => new { ri.ReturnRequestId, ri.OrderItemId }).IsUnique();
            e.HasOne(ri => ri.ReturnRequest)
             .WithMany(r => r.Items)
             .HasForeignKey(ri => ri.ReturnRequestId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(ri => ri.OrderItem)
             .WithMany()
             .HasForeignKey(ri => ri.OrderItemId)
             .OnDelete(DeleteBehavior.Restrict);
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

            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(t => t.Order).WithMany().HasForeignKey(t => t.OrderId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.ReturnRequest).WithMany().HasForeignKey(t => t.ReturnRequestId).OnDelete(DeleteBehavior.SetNull);
        });

        // ---------- AiChatMessage ----------
        modelBuilder.Entity<AiChatMessage>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.UserId)
             .IsRequired()
             .HasMaxLength(AiChatMessage.UserIdMaxLength);
            e.Property(m => m.EffectiveRole)
             .IsRequired()
             .HasMaxLength(AiChatMessage.EffectiveRoleMaxLength);
            e.Property(m => m.SenderRole)
             .IsRequired()
             .HasMaxLength(AiChatMessage.SenderRoleMaxLength);
            e.Property(m => m.Content)
             .IsRequired()
             .HasMaxLength(AiChatMessage.ContentMaxLength);
            e.Property(m => m.CitationsJson).HasMaxLength(AiChatMessage.CitationsJsonMaxLength);
            e.Property(m => m.CreatedAtUtc).IsRequired();
            e.HasIndex(m => new { m.UserId, m.EffectiveRole, m.Id });
            e.HasOne<AppUser>()
             .WithMany()
             .HasForeignKey(m => m.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- VectorSyncOutbox ----------
        modelBuilder.Entity<VectorSyncOutbox>(e =>
        {
            e.HasKey(x => x.Id);
            e.ToTable("VectorSyncOutbox");
            e.Property(x => x.EntityType)
             .HasConversion<string>()
             .IsRequired()
             .HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.EntityTypeMaxLength);
            e.Property(x => x.EntityId)
             .IsRequired()
             .HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.EntityIdMaxLength);
            e.Property(x => x.Action)
             .HasConversion<string>()
             .IsRequired()
             .HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.ActionMaxLength);
            e.Property(x => x.ContentHash).HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.HashMaxLength);
            e.Property(x => x.MetadataHash).HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.HashMaxLength);
            e.Property(x => x.OccurredAtUtc).IsRequired();
            e.Property(x => x.Status)
             .HasConversion<string>()
             .IsRequired()
             .HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.StatusMaxLength);
            e.Property(x => x.RetryCount).HasDefaultValue(0);
            e.Property(x => x.LastError).HasMaxLength(TaiNgheVN.Core.Entities.VectorSyncOutbox.LastErrorMaxLength);
            e.HasIndex(x => new { x.Status, x.NextRetryAtUtc, x.OccurredAtUtc });
            e.HasIndex(x => new { x.EntityType, x.EntityId, x.OccurredAtUtc });
        });

        // ---------- VectorSyncCheckpoint ----------
        modelBuilder.Entity<VectorSyncCheckpoint>(e =>
        {
            e.HasKey(x => x.Id);
            e.ToTable("VectorSyncCheckpoints");
            e.Property(x => x.Name).IsRequired().HasMaxLength(VectorSyncCheckpoint.NameMaxLength);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.StartedAtUtc).IsRequired();
            e.Property(x => x.CompletedAtUtc);
        });

        // ---------- EmailOutbox ----------
        modelBuilder.Entity<EmailOutboxMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.ToTable("EmailOutbox");
            e.Property(x => x.ToEmail).IsRequired().HasMaxLength(EmailOutboxMessage.ToEmailMaxLength);
            e.Property(x => x.Subject).IsRequired().HasMaxLength(EmailOutboxMessage.SubjectMaxLength);
            e.Property(x => x.HtmlBody).IsRequired();
            e.Property(x => x.Status)
             .HasConversion<string>()
             .IsRequired()
             .HasMaxLength(EmailOutboxMessage.StatusMaxLength);
            e.Property(x => x.RetryCount).HasDefaultValue(0);
            e.Property(x => x.CreatedAtUtc).IsRequired();
            e.Property(x => x.LastError).HasMaxLength(EmailOutboxMessage.LastErrorMaxLength);
            e.HasIndex(x => new { x.Status, x.NextRetryAtUtc, x.CreatedAtUtc });
        });
    }
}
