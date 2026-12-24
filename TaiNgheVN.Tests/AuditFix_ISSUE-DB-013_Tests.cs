using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Data;

namespace TaiNgheVN.Tests;

/// <summary>
/// Regression tests for ISSUE-DB-013 (demo seed stock/log/revenue coherence):
/// - Demo orders must deduct stock through StockService and carry StockLog Sale entries
///   matching each OrderItem, plus CancelReturn reversal for cancelled orders.
/// - Demo orders must snapshot membership/coupon discounts and shipping fee using OrderMath.
/// - Demo Approved/Completed returns must use the proportional refund formula, restock with
///   Return#id StockLog entries, claw back points through the durable ledger, and sync the
///   Order/OrderItem refund snapshots.
/// - Re-running the seeder must stay idempotent.
/// Every harness builds SQLite through real EF migrations (Database.MigrateAsync).
/// </summary>
public class AuditFix_ISSUE_DB_013_Tests
{
    private sealed class SeedEnv : IAsyncDisposable
    {
        private SeedEnv(string dbPath) => DbPath = dbPath;

        public string DbPath { get; }

        public static Task<SeedEnv> CreateAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"tainghevn-db013-{Guid.NewGuid():N}.db");
            return Task.FromResult(new SeedEnv(path));
        }

        private ServiceProvider BuildProvider()
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
            services.AddIdentity<AppUser, IdentityRole>(o =>
            {
                o.Password.RequireDigit = true;
                o.Password.RequireLowercase = true;
                o.Password.RequireUppercase = true;
                o.Password.RequireNonAlphanumeric = true;
                o.Password.RequiredLength = 6;
                o.User.RequireUniqueEmail = true;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
            services.AddHttpContextAccessor();
            return services.BuildServiceProvider();
        }

        public async Task SeedAsync(Func<IServiceProvider, AppDbContext, Task>? beforeSeed = null)
        {
            await using var provider = BuildProvider();
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();

            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var role in new[] { "Admin", "Manager", "Customer" })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    var createRole = await roleManager.CreateAsync(new IdentityRole(role));
                    Assert.True(createRole.Succeeded, string.Join("; ", createRole.Errors.Select(e => e.Description)));
                }
            }

            var userManager = sp.GetRequiredService<UserManager<AppUser>>();
            const string adminEmail = "admin@tainghe.vn";
            if (await userManager.FindByEmailAsync(adminEmail) is null)
            {
                var admin = new AppUser
                {
                    UserName = adminEmail,
                    Email = adminEmail,
                    FullName = "Quản Trị Viên",
                    EmailConfirmed = true,
                    MembershipPoints = 10_000
                };
                var createAdmin = await userManager.CreateAsync(admin, "Admin@123");
                Assert.True(createAdmin.Succeeded, string.Join("; ", createAdmin.Errors.Select(e => e.Description)));
                var addRole = await userManager.AddToRoleAsync(admin, "Admin");
                Assert.True(addRole.Succeeded, string.Join("; ", addRole.Errors.Select(e => e.Description)));
            }

            if (beforeSeed is not null)
                await beforeSeed(sp, db);

            await DemoDataSeeder.SeedAsync(sp);
        }

        public async Task<T> QueryAsync<T>(Func<IServiceProvider, AppDbContext, Task<T>> query)
        {
            await using var provider = BuildProvider();
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            return await query(sp, db);
        }

        public async ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            await Task.CompletedTask;
            foreach (var suffix in new[] { "", "-shm", "-wal" })
            {
                var file = DbPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
        }
    }

    /// <summary>
    /// Approximates Program.SeedExtendedCatalogAsync so Development demo orders have the
    /// same broad product/variant stock the real app sees (migrated DB only has 6 products).
    /// </summary>
    private static async Task SeedExtendedCatalogAsync(AppDbContext db)
    {
        foreach (var cat in ExtendedCatalogSeed.ExtraCategories)
        {
            if (!await db.Categories.AnyAsync(c => c.Id == cat.Id))
            {
                db.Categories.Add(new Category
                {
                    Id = cat.Id,
                    Name = cat.Name,
                    Description = cat.Description,
                    SortOrder = cat.SortOrder
                });
            }
        }
        await db.SaveChangesAsync();

        var catalog = ExtendedCatalogSeed.Catalog;
        foreach (var item in catalog)
        {
            if (await db.Products.AnyAsync(p => p.Name == item.Product.Name)) continue;
            item.Product.CategoryId = item.Product.CategoryId is >= 1 and <= 8 ? item.Product.CategoryId : 1;
            db.Products.Add(item.Product);
        }
        await db.SaveChangesAsync();

        var usedSkus = (await db.ProductVariants.Select(v => v.SKU).ToListAsync())
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in catalog)
        {
            var product = item.Product;
            if (product.Id == 0) continue;
            foreach (var seedVariant in item.Variants)
            {
                var sku = seedVariant.Sku;
                if (!usedSkus.Add(sku))
                {
                    sku = $"{sku}-{product.Id}";
                    while (!usedSkus.Add(sku)) sku += "X";
                }
                var variant = ExtendedCatalogSeed.CreateVariant(product, seedVariant, sku);
                variant.ProductId = product.Id;
                db.ProductVariants.Add(variant);
            }
            product.Stock = item.Variants.Sum(v => v.Stock);
        }
        await db.SaveChangesAsync();
    }

    private static MembershipLevel LevelFromSnapshotPercent(int discountPercent) => discountPercent switch
    {
        5 => MembershipLevel.Gold,
        3 => MembershipLevel.Silver,
        0 => MembershipLevel.Bronze,
        _ => throw new Xunit.Sdk.XunitException($"Unexpected seeded DiscountPercent {discountPercent}.")
    };

    private static string EmailFor(int index) => $"demo{index + 1:D2}@tainghe.vn";

    private static int ExpectedInitialDemoPoints(int index) => (index % 3) switch
    {
        0 => 6_000 + index * 180,
        1 => 2_000 + index * 60,
        _ => 200 + index * 25
    };

    [Fact]
    public async Task SeedAsync_DemoOrders_DeductStockWithMatchingSaleLogs_AndSnapshotDiscountsShipping()
    {
        await using var env = await SeedEnv.CreateAsync();
        var initialVariantStock = new Dictionary<int, int>();
        var initialProductStock = new Dictionary<int, int>();

        await env.SeedAsync(async (_, db) =>
        {
            await SeedExtendedCatalogAsync(db);
            initialVariantStock = await db.ProductVariants.AsNoTracking()
                .ToDictionaryAsync(v => v.Id, v => v.Stock);
            initialProductStock = await db.Products.AsNoTracking()
                .ToDictionaryAsync(p => p.Id, p => p.Stock);
        });

        var snapshot = await env.QueryAsync(async (_, db) =>
        {
            var demoUsers = await db.Users.AsNoTracking()
                .Where(u => u.Email != null && u.Email.StartsWith("demo") && u.Email.EndsWith("@tainghe.vn"))
                .ToListAsync();
            var demoIds = demoUsers.Select(u => u.Id).ToList();
            var orders = await db.Orders.AsNoTracking()
                .Include(o => o.OrderItems)
                .Where(o => o.UserId != null && demoIds.Contains(o.UserId))
                .OrderBy(o => o.Id)
                .ToListAsync();
            var logs = await db.StockLogs.AsNoTracking().ToListAsync();
            var products = await db.Products.AsNoTracking().ToListAsync();
            var variants = await db.ProductVariants.AsNoTracking().ToListAsync();
            var coupons = await db.Coupons.AsNoTracking().ToListAsync();
            var addresses = await db.UserAddresses.AsNoTracking()
                .Where(a => demoIds.Contains(a.UserId))
                .ToListAsync();
            return new { demoUsers, orders, logs, products, variants, coupons, addresses };
        });

        Assert.Equal(100, snapshot.orders.Count);

        foreach (var order in snapshot.orders)
        {
            Assert.True(order.OrderItems.Count > 0, $"Order #{order.Id} must have items.");

            var level = LevelFromSnapshotPercent(order.DiscountPercent);
            var expectedMembership = OrderMath.MembershipDiscountAmount(order.Total, level);
            Assert.Equal(expectedMembership, order.MembershipDiscountAmount);

            var coupon = order.CouponCode is null
                ? null
                : snapshot.coupons.FirstOrDefault(c => c.Code == order.CouponCode);
            var expectedCoupon = coupon is null
                ? 0
                : OrderMath.CouponDiscountAmount(order.Total, order.CouponDiscountPercent, coupon.MaxDiscountAmount);
            Assert.Equal(expectedCoupon, order.CouponDiscountAmount);

            var defaultAddress = snapshot.addresses
                .Where(a => a.UserId == order.UserId)
                .OrderByDescending(a => a.IsDefault)
                .FirstOrDefault();
            var expectedShipping = ShippingFeeCalculator.Calculate(
                defaultAddress?.Province, defaultAddress?.District, order.Total, level).Fee;
            Assert.Equal(expectedShipping, order.ShippingFee);

            var expectedDiscountedTotal = OrderMath.GrandTotalWithShipping(
                order.Total, order.MembershipDiscountAmount, order.CouponDiscountAmount, order.ShippingFee);
            Assert.Equal(expectedDiscountedTotal, order.DiscountedTotal);

            var goodsTotal = OrderMath.GrandTotal(
                order.Total, order.MembershipDiscountAmount, order.CouponDiscountAmount);
            Assert.Equal((int)(goodsTotal / 10_000), order.PointsEarned);

            var orderRef = $"Order#{order.Id}";
            foreach (var item in order.OrderItems)
            {
                var saleLogs = snapshot.logs.Where(l =>
                    l.Type == StockChangeType.Sale &&
                    l.ReferenceId == orderRef &&
                    l.ProductId == item.ProductId &&
                    l.VariantId == item.VariantId &&
                    l.ChangeQty == -item.Quantity).ToList();
                Assert.True(saleLogs.Count == 1,
                    $"Order #{order.Id} item product {item.ProductId}/variant {item.VariantId} " +
                    $"needs exactly one matching Sale StockLog (found {saleLogs.Count}).");
            }

            if (order.Status == OrderStatus.Cancelled)
            {
                foreach (var item in order.OrderItems)
                {
                    var cancelLogs = snapshot.logs.Where(l =>
                        l.Type == StockChangeType.CancelReturn &&
                        l.ReferenceId == orderRef &&
                        l.ProductId == item.ProductId &&
                        (item.VariantId.HasValue
                            ? l.VariantId == item.VariantId
                            : l.VariantId == null) &&
                        l.ChangeQty == item.Quantity).ToList();
                    Assert.True(cancelLogs.Count >= 1,
                        $"Cancelled order #{order.Id} must reverse its sale through a CancelReturn StockLog.");
                }
            }
        }

        foreach (var log in snapshot.logs)
            Assert.Equal(log.OldStock + log.ChangeQty, log.NewStock);

        foreach (var product in snapshot.products)
        {
            var productVariants = snapshot.variants.Where(v => v.ProductId == product.Id).ToList();
            if (productVariants.Count > 0)
            {
                Assert.Equal(product.Stock, productVariants.Sum(v => v.Stock));
                foreach (var variant in productVariants)
                {
                    var netLogged = snapshot.logs
                        .Where(l => l.ProductId == product.Id && l.VariantId == variant.Id)
                        .Sum(l => l.ChangeQty);
                    Assert.True(initialVariantStock[variant.Id] + netLogged == variant.Stock,
                        $"Variant {variant.Id} product {product.Id}: initial {initialVariantStock[variant.Id]} " +
                        $"net {netLogged} expected {initialVariantStock[variant.Id] + netLogged} actual {variant.Stock}. Logs: " +
                        string.Join(" | ", snapshot.logs
                            .Where(l => l.ProductId == product.Id && l.VariantId == variant.Id)
                            .Select(l => $"#{l.Id} {l.Type} {l.ChangeQty} {l.OldStock}->{l.NewStock} {l.ReferenceId} {l.Note}")));
                }
            }
            else
            {
                var netLogged = snapshot.logs
                    .Where(l => l.ProductId == product.Id && l.VariantId == null)
                    .Sum(l => l.ChangeQty);
                Assert.Equal(initialProductStock[product.Id] + netLogged, product.Stock);
            }
        }

        // Re-running the Development seeder must not duplicate orders or stock logs.
        await env.SeedAsync();
        var afterSecondRun = await env.QueryAsync(async (_, db) => new
        {
            OrderCount = await db.Orders.CountAsync(),
            StockLogCount = await db.StockLogs.CountAsync(),
            ReturnCount = await db.ReturnRequests.CountAsync()
        });
        Assert.Equal(snapshot.orders.Count, afterSecondRun.OrderCount);
        Assert.Equal(snapshot.logs.Count, afterSecondRun.StockLogCount);
    }

    [Fact]
    public async Task SeedAsync_DemoReturns_UseProportionalRefund_RestockAndClawbackWithLedger()
    {
        await using var env = await SeedEnv.CreateAsync();
        await env.SeedAsync(async (_, db) => await SeedExtendedCatalogAsync(db));

        var snapshot = await env.QueryAsync(async (_, db) =>
        {
            var demoUsers = await db.Users.AsNoTracking()
                .Where(u => u.Email != null && u.Email.StartsWith("demo") && u.Email.EndsWith("@tainghe.vn"))
                .ToListAsync();
            var orders = await db.Orders.AsNoTracking()
                .Include(o => o.OrderItems)
                .Include(o => o.OrderLogs)
                .ToListAsync();
            var returns = await db.ReturnRequests.AsNoTracking()
                .Include(r => r.Items)
                .OrderBy(r => r.Id)
                .ToListAsync();
            var logs = await db.StockLogs.AsNoTracking().ToListAsync();
            var pointTransactions = await db.PointTransactions.AsNoTracking()
                .OrderBy(t => t.Id)
                .ToListAsync();
            return new { demoUsers, orders, returns, logs, pointTransactions };
        });

        var orderById = snapshot.orders.ToDictionary(o => o.Id);
        var refundedStatuses = new[] { ReturnStatus.Approved, ReturnStatus.Completed };

        Assert.True(snapshot.returns.Count(r => refundedStatuses.Contains(r.Status)) >= 2,
            "Demo UX must keep Approved/Completed return examples.");
        Assert.Contains(snapshot.returns, r => r.Status == ReturnStatus.Pending);
        Assert.Contains(snapshot.returns, r => r.Status == ReturnStatus.Rejected);

        var proportionalEvidence = 0;

        foreach (var request in snapshot.returns)
        {
            var order = orderById[request.OrderId];
            var lines = ReturnRefundCalculator.ToLines(request.Items);
            Assert.NotEmpty(lines);
            var line = lines[0];
            var item = order.OrderItems.Single(oi => oi.Id == line.OrderItemId);
            var requestRef = $"Return#{request.Id}";

            var deliveredLog = order.OrderLogs
                .Where(l => l.NewStatus == OrderStatus.Delivered &&
                            l.OldStatus != OrderStatus.Delivered)
                .OrderByDescending(l => l.Timestamp)
                .FirstOrDefault();
            var deliveredAt = ReturnEligibility.ResolveDeliveredAtUtc(order.OrderDate, deliveredLog?.Timestamp);
            Assert.True(request.RequestedAt >= deliveredAt,
                $"Return #{request.Id} RequestedAt must not precede Delivered.");
            Assert.True(request.RequestedAt <= deliveredAt.AddDays(ReturnEligibility.ReturnWindowDays).AddSeconds(1),
                $"Return #{request.Id} RequestedAt must stay inside the 7-day return window.");
            Assert.True(request.RequestedAt <= DateTime.UtcNow.AddSeconds(5),
                $"Return #{request.Id} RequestedAt must not be in the future.");

            if (refundedStatuses.Contains(request.Status))
            {
                var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);
                var expectedRefund = OrderMath.RefundAmount(
                    item.UnitPrice, line.Quantity, order.Total, goodsPaidTotal);
                var gross = item.UnitPrice * line.Quantity;
                Assert.True(expectedRefund > 0, $"Refunded return #{request.Id} must have a positive refund.");
                Assert.Equal(expectedRefund, request.RefundAmount);
                if (expectedRefund < gross)
                    proportionalEvidence++;

                var expectedRevoke = OrderMath.RevokePoints(order.PointsEarned, expectedRefund, goodsPaidTotal);
                Assert.True(expectedRevoke > 0, $"Refunded return #{request.Id} must compute a points clawback.");
                Assert.Equal(expectedRevoke, request.PointsRevoked);

                var restockLogs = snapshot.logs.Where(l =>
                    l.Type == StockChangeType.CancelReturn &&
                    l.ReferenceId == requestRef &&
                    l.ProductId == item.ProductId &&
                    (item.VariantId.HasValue
                        ? l.VariantId == item.VariantId
                        : l.VariantId == null)).ToList();
                Assert.NotEmpty(restockLogs);
                Assert.Equal(line.Quantity, restockLogs.Sum(l => l.ChangeQty));

                var ledger = snapshot.pointTransactions.Where(t =>
                    t.Reference == $"{requestRef}:Revoked").ToList();
                var mutation = Assert.Single(ledger);
                Assert.Equal(PointTransactionType.Revoked, mutation.Type);
                Assert.Equal(request.Id, mutation.ReturnRequestId);
                Assert.Equal(order.Id, mutation.OrderId);
                Assert.Equal(order.UserId, mutation.UserId);
                Assert.Equal(expectedRevoke, mutation.RequestedPoints);
                Assert.True(mutation.PointsDelta <= 0);
                Assert.True(mutation.DebtDelta >= 0);
                Assert.Equal(expectedRevoke, -mutation.PointsDelta + mutation.DebtDelta);

                Assert.Equal(expectedRefund, order.RefundedAmount);
                Assert.Equal(line.Quantity, item.ReturnedQuantity);
                Assert.True(request.ResolvedAt.HasValue && request.ResolvedAt.Value >= request.RequestedAt);

                var expectedPayment = OrderMath.IsFullyRefunded(order)
                    ? PaymentStatus.Refunded
                    : PaymentStatus.Paid;
                Assert.Equal(expectedPayment, order.PaymentStatus);

                var returnTimelineLogs = order.OrderLogs
                    .Where(l => l.Note != null && l.Note.Contains($"Đổi trả #{request.Id}", StringComparison.Ordinal))
                    .ToList();
                Assert.Contains(order.OrderLogs, l =>
                    l.Note != null && l.Note.Contains($"Đổi trả #{request.Id}", StringComparison.Ordinal));
                var timelineLog = Assert.Single(returnTimelineLogs);
                Assert.Equal(order.Status, timelineLog.OldStatus);
                Assert.Equal(order.Status, timelineLog.NewStatus);
                Assert.False(string.IsNullOrWhiteSpace(timelineLog.PerformedBy));
                Assert.NotNull(timelineLog.UserId);
                Assert.True(timelineLog.Timestamp >= request.RequestedAt);
                Assert.True(timelineLog.Timestamp <= DateTime.UtcNow.AddSeconds(5));
                Assert.StartsWith($"Đổi trả #{request.Id} đã duyệt: hoàn ", timelineLog.Note);
                Assert.True(timelineLog.Note!.Length <= 500);
            }
            else
            {
                Assert.Equal(0, request.RefundAmount);
                Assert.Equal(0, request.PointsRevoked);
                Assert.DoesNotContain(snapshot.logs, l =>
                    l.Type == StockChangeType.CancelReturn && l.ReferenceId == requestRef);
                Assert.DoesNotContain(snapshot.pointTransactions, t =>
                    t.Reference == $"{requestRef}:Revoked");
                Assert.Equal(0, order.RefundedAmount);
                Assert.Equal(0, item.ReturnedQuantity);
                Assert.DoesNotContain(order.OrderLogs, l =>
                    l.Note != null && l.Note.Contains($"Đổi trả #{request.Id}", StringComparison.Ordinal));
            }
        }

        Assert.True(proportionalEvidence > 0,
            "Seeded refunded returns must exercise the proportional discount allocation formula. " +
            string.Join(" | ", snapshot.returns.Select(r =>
            {
                var o = orderById[r.OrderId];
                return $"R#{r.Id} {r.Status} order#{o.Id} total={o.Total} mem={o.MembershipDiscountAmount} coupon={o.CouponDiscountAmount} ship={o.ShippingFee} refund={r.RefundAmount}";
            })));

        // Ledger rows must reconcile to each demo user's final balance/debt from initial seeded points.
        foreach (var user in snapshot.demoUsers)
        {
            var indexText = user.Email!.Substring(4, 2);
            var index = int.Parse(indexText, System.Globalization.CultureInfo.InvariantCulture) - 1;
            var expectedInitial = ExpectedInitialDemoPoints(index);
            var ledger = snapshot.pointTransactions
                .Where(t => t.UserId == user.Id)
                .OrderBy(t => t.Id)
                .ToList();
            var cumulativePoints = 0;
            var cumulativeDebt = 0;
            foreach (var row in ledger)
            {
                cumulativePoints += row.PointsDelta;
                cumulativeDebt += row.DebtDelta;
                Assert.Equal(expectedInitial + cumulativePoints, row.BalanceAfter);
                Assert.Equal(cumulativeDebt, row.DebtAfter);
            }
            Assert.Equal(expectedInitial + cumulativePoints, user.MembershipPoints);
            Assert.Equal(cumulativeDebt, user.PointsDebt);
        }
    }
}
