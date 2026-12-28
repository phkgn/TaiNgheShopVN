using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Data;

/// <summary>
/// Dữ liệu demo dày cho toàn bộ storefront + admin: khách hàng, đơn hàng,
/// đánh giá, đổi trả, nhập kho, chat, wishlist, coupon, banner...
/// Idempotent: chạy lại không nhân đôi dữ liệu.
/// </summary>
public static class DemoDataSeeder
{
    private const string DemoPassword = "Demo@123";

    private static readonly string[] Names =
    {
        "Nguyễn Minh Anh", "Trần Quốc Bảo", "Lê Hoàng Nam", "Phạm Thu Trang", "Võ Đức Huy",
        "Đặng Ngọc Lan", "Bùi Thanh Tùng", "Hồ Mai Chi", "Ngô Gia Hân", "Trương Văn Long",
        "Lý Thị Hương", "Đỗ Anh Tuấn", "Nguyễn Khánh Linh", "Trần Hữu Phước", "Lê Bảo Ngọc",
        "Phạm Quốc Việt", "Vũ Hoài An", "Đinh Công Sơn", "Hoàng Yến Nhi", "Nguyễn Đức Thịnh",
        "Trần Mỹ Duyên", "Lê Tuấn Kiệt", "Phạm Thanh Hà", "Võ Minh Triết", "Đặng Thuỳ Dương",
        "Bùi Quang Dũng", "Hồ Nhật Nam", "Ngô Phương Thảo", "Trương Đình Khôi", "Lý Gia Bảo",
        "Đỗ Thị Kim Ngân", "Nguyễn Văn Hậu", "Trần Thị Ánh", "Lê Trung Hiếu", "Phạm Diệu Linh",
        "Vũ Quốc Cường", "Đinh Bảo Châu", "Hoàng Minh Quân", "Nguyễn Thuỳ Linh", "Trần Đức Anh",
        "Nguyễn Hải Đăng", "Trần Bảo Vy", "Lê Quang Huy", "Phạm Mai Phương", "Võ Thành Đạt",
        "Đặng Kim Oanh", "Bùi Anh Khoa", "Hồ Thanh Tâm", "Ngô Đức Duy", "Trương Mỹ Hạnh"
    };

    // Các bộ (Tỉnh/Thành, Quận/Huyện, Phường/Xã) hợp lệ theo VnLocationsService, dùng cùng chỉ số
    // để địa chỉ demo luôn khớp quan hệ hành chính (ISSUE-PRICING-001).
    private static readonly string[] Provinces =
    {
        "Thành phố Hồ Chí Minh", "Thành phố Hà Nội", "Thành phố Đà Nẵng", "Thành phố Hải Phòng", "Thành phố Cần Thơ",
        "Tỉnh Bình Dương", "Tỉnh Đồng Nai", "Tỉnh Khánh Hòa", "Thành phố Huế", "Tỉnh Nghệ An"
    };

    private static readonly string[] Districts =
    {
        "Quận 1", "Quận Ba Đình", "Quận Hải Châu", "Quận Lê Chân", "Quận Ninh Kiều",
        "Thành phố Thủ Dầu Một", "Thành phố Biên Hòa", "Thành phố Nha Trang", "Quận Thuận Hóa", "Thành phố Vinh"
    };

    private static readonly string[] Wards =
    {
        "Phường Bến Nghé", "Phường Điện Biên", "Phường Thạch Thang", "Phường An Biên", "Phường An Hòa",
        "Phường Phú Cường", "Phường Trảng Dài", "Phường Vĩnh Hòa", "Phường Phú Hội", "Phường Lê Lợi"
    };

    private static readonly string[] Streets =
    {
        "12 Nguyễn Huệ", "45 Lê Lợi", "88 Nguyễn Trãi", "120 Cách Mạng Tháng 8",
        "27 Phan Xích Long", "56 Trần Duy Hưng", "9 Chùa Bộc", "34 Bạch Đằng",
        "71 Lạch Tray", "15 Hòa Bình", "203 Võ Văn Ngân", "18 Phan Đăng Lưu"
    };

    private static readonly string[] Comments =
    {
        "Âm thanh chi tiết, đeo êm cả ngày. Đóng gói kỹ, giao nhanh.",
        "Chống ồn tốt hơn mình mong đợi, pin dùng cả tuần mới phải sạc.",
        "Đúng mô tả, hàng chính hãng có tem và phiếu bảo hành đầy đủ.",
        "Form ôm tai vừa phải, đeo 2 tiếng không bị đau. Rất đáng tiền.",
        "Bass hơi nhiều so với gu của mình nhưng tổng thể vẫn rất ổn.",
        "Mic rõ, kết nối ổn định, họp online không bị rè.",
        "Âm trường rộng, nghe nhạc acoustic rất hay.",
        "Shop tư vấn nhiệt tình, giao đúng hẹn. Sẽ ủng hộ tiếp.",
        "Chất âm cân bằng, pin trâu, tai nghe nhẹ và thoáng.",
        "Mình dùng cho gaming, định vị tiếng bước chân khá tốt.",
        "Giá hợp lý so với chất lượng, phụ kiện đi kèm đầy đủ.",
        "Tai nghe nhỏ gọn, đeo lâu không mỏi, case chắc chắn.",
        "Kết nối đa thiết bị mượt, chuyển máy nhanh.",
        "Màu ngoài đẹp hơn ảnh, đóng gói cẩn thận.",
        "Đổi trả nhanh, mình đổi size eartips được hỗ trợ ngay.",
        "Chống ồn tạm ổn với tầm giá, phù hợp đi làm hằng ngày.",
        "Đeo hơi chặt với tai to, nhưng cách âm tốt nên mình giữ lại.",
        "Sản phẩm mới, seal còn nguyên, nghe thử tại shop rất ưng.",
        "Treble hơi sáng, cần burn-in vài ngày sẽ mượt hơn.",
        "Pin đúng như công bố, sạc nhanh và case nhỏ gọn.",
        "Một lựa chọn tốt trong phân khúc, không có gì để chê.",
        "Lần đầu mua online mà trải nghiệm rất yên tâm.",
        "Âm thanh ấm, dễ nghe, phù hợp nghe podcast.",
        "Giao hàng nhanh, nhân viên gọi xác nhận trước khi giao."
    };

    private static readonly string[] SubscriberEmails =
    {
        "an.nguyen@gmail.com", "bao.tran@yahoo.com", "chi.le@gmail.com", "dung.pham@outlook.com",
        "huy.vo@gmail.com", "lan.dang@gmail.com", "tung.bui@yahoo.com", "mai.ho@gmail.com",
        "han.ngo@gmail.com", "long.truong@outlook.com", "huong.ly@gmail.com", "tuan.do@gmail.com",
        "linh.nguyen@gmail.com", "phuoc.tran@gmail.com", "ngoc.le@yahoo.com", "viet.pham@gmail.com",
        "an.vu@outlook.com", "son.dinh@gmail.com"
    };

    private static readonly string[] ReturnReasons =
    {
        "Tai nghe bị rè ở tai trái khi tăng âm lượng.",
        "Sản phẩm nhận được khác màu so với đơn đặt.",
        "Case sạc không lên đèn, đã thử nhiều dây.",
        "Muốn đổi sang size eartips lớn hơn.",
        "Tai nghe bị lỗi kết nối Bluetooth, chập chờn.",
        "Sản phẩm bị trầy nhẹ ở phần headband khi mở hộp."
    };

    private static readonly string[] ReturnNotes =
    {
        "Đã kiểm tra, xác nhận lỗi từ nhà sản xuất.",
        "Khách đổi size, sản phẩm còn đủ phụ kiện.",
        "Không đủ điều kiện đổi trả do sản phẩm đã qua sử dụng.",
        "Đã hoàn tiền qua chuyển khoản.",
        "Đã gửi sản phẩm thay thế cho khách."
    };

    public static async Task SeedAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var userManager = services.GetRequiredService<UserManager<AppUser>>();

        // Bảo đảm có danh mục/sản phẩm nền khi DB mới tách khỏi InitFull migration.
        await AppDataSeeder.SeedBaselineIfEmptyAsync(db);
        if (!await db.Products.AnyAsync())
            await AppDataSeeder.SeedExtendedCatalogAsync(db);

        // Coupon trước để đơn demo có mã hợp lệ.
        await EnsureCouponsAsync(db);
        var users = await EnsureDemoUsersAsync(userManager, db);
        await EnsureAddressesAsync(db, users);
        await EnsureOrdersAsync(db, userManager, users);
        // ISSUE-DB-018: TimesUsed là counter dẫn xuất từ Orders chưa hủy (không hardcode
        // trong plan coupon), nên đối soát lại sau khi tạo đơn demo — idempotent mỗi lần seed.
        await CouponUsageReconciler.ReconcileAsync(db);
        await EnsureReturnsAsync(db);
        await EnsureReviewsAsync(db, users);
        await EnsureReviewCoverageAsync(db, users);
        await EnsureSubscribersAsync(db);
        await EnsurePurchaseOrdersAsync(db);
        await EnsureStockLogsAsync(db);
        await EnsureChatAsync(db, users);
        await EnsureWishlistAndCartsAsync(db, users);
        await EnsureBannersAsync(db);
        await EnsureAuditLogsAsync(db);
    }

    private static string EmailFor(int index) => $"demo{index + 1:D2}@tainghe.vn";

    private static string PhoneFor(int index) => "09" + (10_000_000 + index * 137_911).ToString("D8");

    private static int PointsFor(int index) => (index % 3) switch
    {
        0 => 6_000 + index * 180,   // Vàng
        1 => 2_000 + index * 60,    // Bạc
        _ => 200 + index * 25       // Đồng
    };

    private static async Task<List<AppUser>> EnsureDemoUsersAsync(UserManager<AppUser> userManager, AppDbContext db)
    {
        var users = new List<AppUser>(Names.Length);
        for (var i = 0; i < Names.Length; i++)
        {
            var email = EmailFor(i);
            var user = await userManager.FindByEmailAsync(email);
            if (user is null)
            {
                var province = Provinces[i % Provinces.Length];
                var district = Districts[i % Districts.Length];
                var ward = Wards[i % Wards.Length];
                var street = Streets[i % Streets.Length];

                user = new AppUser
                {
                    UserName = email,
                    Email = email,
                    FullName = Names[i],
                    PhoneNumber = PhoneFor(i),
                    Address = $"{street}, {ward}, {district}, {province}",
                    MembershipPoints = PointsFor(i),
                    EmailConfirmed = true
                };

                var result = await userManager.CreateAsync(user, DemoPassword);
                if (!result.Succeeded) continue;
                await userManager.AddToRoleAsync(user, "Customer");
            }
            else if (user.MembershipPoints == i)
            {
                // Repair dữ liệu demo bị seed bởi phiên bản precedence cũ.
                user.MembershipPoints = PointsFor(i);
                await userManager.UpdateAsync(user);
            }
            users.Add(user);
        }

        // Đảm bảo các user cũ cũng có role Customer (nếu DB seed từ phiên bản trước).
        foreach (var user in users.Where(u => u.Email is not null && u.Email.StartsWith("demo", StringComparison.OrdinalIgnoreCase)))
        {
            if (!await userManager.IsInRoleAsync(user, "Customer"))
                await userManager.AddToRoleAsync(user, "Customer");
        }

        return users;
    }

    private static async Task EnsureAddressesAsync(AppDbContext db, List<AppUser> users)
    {
        var existing = await db.UserAddresses
            .Select(a => a.UserId)
            .Distinct()
            .ToListAsync();
        var hasAddress = existing.ToHashSet();

        for (var i = 0; i < users.Count; i++)
        {
            var user = users[i];
            if (hasAddress.Contains(user.Id)) continue;

            var province = Provinces[i % Provinces.Length];
            var district = Districts[i % Districts.Length];
            var ward = Wards[i % Wards.Length];
            var street = Streets[i % Streets.Length];
            var addressPhone = TaiNgheVN.Core.Validation.VnPhone.IsValid(user.PhoneNumber)
                ? user.PhoneNumber!.Trim()
                : PhoneFor(i);

            db.UserAddresses.Add(new UserAddress
            {
                UserId = user.Id,
                ReceiverName = user.FullName,
                Phone = addressPhone,
                Province = province,
                District = district,
                Ward = ward,
                Detail = street,
                IsDefault = true,
                CreatedAt = DateTime.UtcNow.AddDays(-200 + i)
            });

            // Mỗi 4 khách có thêm một địa chỉ công ty.
            if (i % 4 == 0)
            {
                db.UserAddresses.Add(new UserAddress
                {
                    UserId = user.Id,
                    ReceiverName = user.FullName,
                    Phone = addressPhone,
                    Province = "Thành phố Hồ Chí Minh",
                    District = "Quận 1",
                    Ward = "Phường Bến Nghé",
                    Detail = $"{18 + i} Tôn Đức Thắng",
                    IsDefault = false,
                    CreatedAt = DateTime.UtcNow.AddDays(-100 + i)
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static OrderStatus PickStatus(int ageDays, Random rng)
    {
        var roll = rng.Next(100);
        if (ageDays > 120)
            return roll < 68 ? OrderStatus.Delivered : roll < 82 ? OrderStatus.Confirmed : OrderStatus.Cancelled;
        if (ageDays > 60)
            return roll < 50 ? OrderStatus.Delivered : roll < 65 ? OrderStatus.Shipped
                : roll < 80 ? OrderStatus.Confirmed : roll < 92 ? OrderStatus.Processing : OrderStatus.Cancelled;
        if (ageDays > 20)
            return roll < 32 ? OrderStatus.Delivered : roll < 50 ? OrderStatus.Shipped
                : roll < 68 ? OrderStatus.Processing : roll < 88 ? OrderStatus.Confirmed : OrderStatus.Cancelled;
        return roll < 25 ? OrderStatus.Pending : roll < 55 ? OrderStatus.Confirmed
            : roll < 75 ? OrderStatus.Processing : roll < 90 ? OrderStatus.Shipped : OrderStatus.Delivered;
    }

    private static async Task EnsureOrdersAsync(AppDbContext db, UserManager<AppUser> userManager, List<AppUser> users)
    {
        var demoIds = users.Select(u => u.Id).ToList();
        if (await db.Orders.AnyAsync(o => o.UserId != null && demoIds.Contains(o.UserId))) return;

        var products = await db.Products
            .Include(p => p.Variants)
            .Where(Product.InStockExpression)
            .OrderBy(p => p.Id)
            .ToListAsync();
        if (products.Count == 0 || demoIds.Count == 0) return;

        var admin = await userManager.FindByEmailAsync("admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;

        var coupons = await db.Coupons
            .Where(Coupon.IsUsableAt(DateTime.UtcNow))
            .ToListAsync();

        var addresses = await db.UserAddresses
            .Where(a => demoIds.Contains(a.UserId))
            .OrderByDescending(a => a.IsDefault)
            .ToListAsync();

        var rng = new Random(20261113);
        var buyers = users.Take(40).ToList();
        var buyerPlan = new List<AppUser>();
        foreach (var buyer in buyers) buyerPlan.Add(buyer);
        while (buyerPlan.Count < 100)
            buyerPlan.Add(buyers[rng.Next(buyers.Count)]);
        // Xáo để ngày đặt không đi theo thứ tự user.
        buyerPlan = buyerPlan.OrderBy(_ => rng.Next()).ToList();

        // Chỉ chọn đơn vị tồn có thật: sản phẩm có biến thể bán theo variant còn hàng;
        // sản phẩm không biến thể dùng Product.Stock. Tránh tạo dòng variant=0 cho SP có variant.
        var options = new List<(Product Product, ProductVariant? Variant)>();
        foreach (var product in products)
        {
            if (product.Variants.Count > 0)
            {
                foreach (var variant in product.Variants.OrderBy(v => v.Id))
                    if (variant.Stock > 0) options.Add((product, variant));
            }
            else if (product.Stock > 0)
            {
                options.Add((product, null));
            }
        }
        if (options.Count == 0) return;

        var reserved = new Dictionary<(int ProductId, int VariantId), int>();
        int Available((Product Product, ProductVariant? Variant) option)
        {
            var key = (option.Product.Id, option.Variant?.Id ?? 0);
            var current = option.Variant?.Stock ?? option.Product.Stock;
            return current - reserved.GetValueOrDefault(key);
        }

        var orders = new List<Order>(100);
        var stock = new StockService(db);
        var relational = db.Database.IsRelational();
        await using var tx = relational
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            for (var i = 0; i < buyerPlan.Count; i++)
            {
                var user = buyerPlan[i];
                var ageDays = i < 4 ? i + 1 : rng.Next(2, 181);
                var orderDate = DateTime.UtcNow
                    .AddDays(-ageDays)
                    .AddHours(-rng.Next(0, 9))
                    .AddMinutes(-rng.Next(0, 60));

                var order = new Order
                {
                    UserId = user.Id,
                    OrderDate = orderDate,
                    PaymentMethod = rng.Next(100) < 65 ? PaymentMethod.COD : PaymentMethod.BankTransfer,
                    Status = i < 4 ? OrderStatus.Pending : PickStatus(ageDays, rng),
                    IsReadByAdmin = !(i < 4)
                };

                var address = addresses.FirstOrDefault(a => a.UserId == user.Id);
                order.ShippingName = user.FullName;
                var legacyAddressPhone = address?.Phone;
                order.ShippingPhone = TaiNgheVN.Core.Validation.VnPhone.IsValid(legacyAddressPhone)
                    ? legacyAddressPhone!.Trim()
                    : TaiNgheVN.Core.Validation.VnPhone.IsValid(user.PhoneNumber)
                        ? user.PhoneNumber!.Trim()
                        : PhoneFor(0);
                order.ShippingAddress = address?.FullAddress ?? user.Address ?? "TP. Hồ Chí Minh";
                order.ShippingProvince = address?.Province;
                order.ShippingDistrict = address?.District;

                var itemCount = rng.Next(1, 4);
                var picked = new HashSet<int>();
                long subtotal = 0;

                for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
                {
                    var preferredQty = rng.Next(100) < 75 ? 1 : 2;
                    (Product? Product, ProductVariant? Variant) chosen = default;
                    var chosenQty = 0;
                    for (var attempt = 0; attempt < 2 && chosenQty == 0; attempt++)
                    {
                        var qty = attempt == 0 ? preferredQty : 1;
                        var candidates = options
                            .Where(o => !picked.Contains(o.Product.Id) && Available(o) >= qty)
                            .ToList();
                        if (candidates.Count == 0) continue;
                        chosen = candidates[rng.Next(candidates.Count)];
                        chosenQty = qty;
                    }
                    if (chosenQty == 0 || chosen.Product is null) break;

                    var product = chosen.Product;
                    var variant = chosen.Variant;
                    picked.Add(product.Id);
                    var key = (product.Id, variant?.Id ?? 0);
                    reserved[key] = reserved.GetValueOrDefault(key) + chosenQty;

                    var unitPrice = variant is null ? product.CurrentPrice : variant.EffectivePrice;
                    var variantInfo = variant is null ? null : $"{variant.Color} - {variant.OptionName}";

                    order.OrderItems.Add(new OrderItem
                    {
                        ProductId = product.Id,
                        VariantId = variant?.Id,
                        VariantInfo = variantInfo,
                        Quantity = chosenQty,
                        UnitPrice = unitPrice
                    });
                    subtotal += unitPrice * chosenQty;
                }

                if (order.OrderItems.Count == 0) continue;

                var membershipPct = user.DiscountPercent;
                var coupon = rng.Next(100) < 25
                    ? coupons.Where(c => c.MinOrderAmount <= subtotal).OrderBy(_ => rng.Next()).FirstOrDefault()
                    : null;

                var membershipAmount = OrderMath.MembershipDiscountAmount(subtotal, user.MembershipLevel);
                var couponPct = coupon?.DiscountPercent ?? 0;
                var couponAmount = OrderMath.CouponDiscountAmount(subtotal, couponPct, coupon?.MaxDiscountAmount ?? 0);
                var goodsTotal = OrderMath.GrandTotal(subtotal, membershipAmount, couponAmount);
                var shippingQuote = ShippingFeeCalculator.Calculate(
                    address?.Province, address?.District, subtotal, user.MembershipLevel);
                var shippingFee = shippingQuote.Fee;
                var grandTotal = OrderMath.GrandTotalWithShipping(
                    subtotal, membershipAmount, couponAmount, shippingFee);

                order.Total = subtotal;
                order.DiscountedTotal = grandTotal;
                order.DiscountPercent = membershipPct;
                order.MembershipDiscountAmount = membershipAmount;
                order.CouponCode = coupon?.Code;
                order.CouponDiscountPercent = couponPct;
                order.CouponDiscountAmount = couponAmount;
                order.ShippingFee = shippingFee;
                order.ShippingZone = shippingQuote.Zone;
                order.ShippingEstimatedDays = shippingQuote.EstimatedDays;
                order.PointsEarned = (int)(goodsTotal / 10_000);

                // Payment state SSOT for demo orders (consistent with fulfillment status).
                if (order.PaymentMethod == PaymentMethod.COD)
                {
                    if (order.Status == OrderStatus.Delivered)
                    {
                        order.PaymentStatus = PaymentStatus.Paid;
                        order.PaidAtUtc = orderDate;
                        order.PaidAmount = grandTotal;
                    }
                    else
                    {
                        order.PaymentStatus = PaymentStatus.Unpaid;
                    }
                }
                else if (order.Status == OrderStatus.Pending || order.Status == OrderStatus.Cancelled)
                {
                    order.PaymentStatus = PaymentStatus.Pending;
                }
                else
                {
                    order.PaymentStatus = PaymentStatus.Paid;
                    order.PaidAtUtc = orderDate;
                    order.PaidAmount = grandTotal;
                    order.ProviderTransactionId = $"DEMO-BANK-{i + 1:D4}";
                }

                AddOrderLogs(order, adminName, adminId, rng);
                orders.Add(order);
            }

            if (orders.Count == 0)
            {
                if (tx is not null) await tx.CommitAsync();
                return;
            }

            db.Orders.AddRange(orders);
            await db.SaveChangesAsync();

            // Trừ kho + ghi StockLog Sale thật cho từng OrderItem trong cùng transaction.
            // Đơn Cancelled hoàn kho ngay để tồn cuối cùng phản ánh đúng trạng thái vận hành.
            foreach (var order in orders)
            {
                var orderRef = $"Order#{order.Id}";
                foreach (var item in order.OrderItems)
                {
                    var product = products.First(p => p.Id == item.ProductId);
                    var (ok, error) = await stock.DeductForSaleAsync(
                        product, item.VariantId ?? 0, item.Quantity, orderRef,
                        "Hệ thống", order.UserId);
                    if (!ok)
                        throw new InvalidOperationException(
                            $"Không thể trừ kho cho đơn demo #{order.Id} (sản phẩm #{item.ProductId}): {error}");
                }
                if (order.Status == OrderStatus.Cancelled)
                    await stock.ReturnOnCancelAsync(order, "Hệ thống", order.UserId);

                // Lưu ngay trong transaction để tracked stock (CancelReturn) không bị
                // ExecuteUpdate + reload của đơn kế tiếp ghi đè trước khi persist.
                await db.SaveChangesAsync();
            }

            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            throw;
        }
    }

    private static void AddOrderLogs(Order order, string adminName, string? adminId, Random rng)
    {
        var steps = new List<OrderStatus> { OrderStatus.Pending };
        switch (order.Status)
        {
            case OrderStatus.Confirmed:
                steps.Add(OrderStatus.Confirmed);
                break;
            case OrderStatus.Processing:
                steps.Add(OrderStatus.Confirmed);
                steps.Add(OrderStatus.Processing);
                break;
            case OrderStatus.Shipped:
                steps.Add(OrderStatus.Confirmed);
                steps.Add(OrderStatus.Processing);
                steps.Add(OrderStatus.Shipped);
                break;
            case OrderStatus.Delivered:
                steps.Add(OrderStatus.Confirmed);
                steps.Add(OrderStatus.Processing);
                steps.Add(OrderStatus.Shipped);
                steps.Add(OrderStatus.Delivered);
                break;
            case OrderStatus.Cancelled:
                steps.Add(OrderStatus.Cancelled);
                break;
        }

        var cursor = order.OrderDate;
        order.OrderLogs.Add(new OrderLog
        {
            Timestamp = cursor,
            PerformedBy = "Hệ thống",
            UserId = null,
            OldStatus = null,
            NewStatus = OrderStatus.Pending,
            Note = "Đơn hàng được tạo."
        });

        for (var i = 1; i < steps.Count; i++)
        {
            cursor = cursor.AddHours(rng.Next(4, 30));
            var newStatus = steps[i];
            order.OrderLogs.Add(new OrderLog
            {
                Timestamp = cursor,
                PerformedBy = adminName,
                UserId = adminId,
                OldStatus = steps[i - 1],
                NewStatus = newStatus,
                Note = newStatus switch
                {
                    OrderStatus.Confirmed => "Đã xác nhận đơn và kiểm tra tồn kho.",
                    OrderStatus.Processing => "Đang đóng gói và chuẩn bị hàng.",
                    OrderStatus.Shipped => "Đã bàn giao cho đơn vị vận chuyển.",
                    OrderStatus.Delivered => "Giao hàng thành công.",
                    OrderStatus.Cancelled => "Khách yêu cầu hủy đơn.",
                    _ => null
                }
            });
        }
    }

    private static async Task EnsureReturnsAsync(AppDbContext db)
    {
        if (await db.ReturnRequests.CountAsync() >= 4) return;

        var usedOrderIds = await db.ReturnRequests.Select(r => r.OrderId).ToListAsync();
        var now = DateTime.UtcNow;
        var orders = await db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.OrderLogs)
            .Include(o => o.User)
            .Where(o => o.Status == OrderStatus.Delivered && !usedOrderIds.Contains(o.Id))
            .OrderByDescending(o => o.OrderDate)
            .Take(40)
            .ToListAsync();

        var eligible = new List<(Order Order, DateTime DeliveredAt)>();
        foreach (var order in orders)
        {
            if (string.IsNullOrEmpty(order.UserId)) continue;
            var deliveredLog = order.OrderLogs
                .Where(l => l.NewStatus == OrderStatus.Delivered)
                .OrderByDescending(l => l.Timestamp)
                .FirstOrDefault();
            var deliveredAt = ReturnEligibility.ResolveDeliveredAtUtc(order.OrderDate, deliveredLog?.Timestamp);
            if (deliveredAt > now) continue; // bỏ đơn có log giao ở tương lai để mốc yêu cầu hợp lệ
            if (!order.OrderItems.Any(i => i.Quantity > 0)) continue;
            eligible.Add((order, deliveredAt));
        }
        if (eligible.Count == 0) return;

        var candidates = eligible.Take(5).ToList();
        // Đảm bảo ví dụ Approved/Completed thể hiện đúng công thức hoàn theo giá đã giảm:
        // nếu cả 2 slot này đều là đơn không giảm giá, thay slot Approved bằng đơn có giảm giá.
        static bool HasDiscount(Order o) => o.MembershipDiscountAmount > 0 || o.CouponDiscountAmount > 0;
        if (candidates.Count >= 5 && !HasDiscount(candidates[2].Order) && !HasDiscount(candidates[4].Order))
        {
            var discountedIndex = eligible.FindIndex(5, x => HasDiscount(x.Order));
            if (discountedIndex >= 0)
                candidates[2] = eligible[discountedIndex];
        }

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;
        var rng = new Random(20261114);
        var statuses = new[]
        {
            ReturnStatus.Pending, ReturnStatus.Pending, ReturnStatus.Approved,
            ReturnStatus.Rejected, ReturnStatus.Completed
        };

        var stock = new StockService(db);
        var points = new MembershipPointsService(db);
        var relational = db.Database.IsRelational();
        await using var tx = relational
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var (order, deliveredAt) = candidates[i];
                var item = order.OrderItems
                    .Where(x => x.Quantity > 0)
                    .OrderBy(x => x.Id)
                    .First();
                var status = statuses[i % statuses.Length];
                var resolved = status is ReturnStatus.Approved or ReturnStatus.Rejected or ReturnStatus.Completed;
                var refunded = status is ReturnStatus.Approved or ReturnStatus.Completed;

                // Yêu cầu hợp lệ trong cửa sổ 7 ngày tính từ Delivered thực tế và không ở tương lai.
                var requestedAt = deliveredAt.AddDays(rng.Next(3, 7));
                if (requestedAt > deliveredAt.AddDays(ReturnEligibility.ReturnWindowDays))
                    requestedAt = deliveredAt.AddDays(ReturnEligibility.ReturnWindowDays);
                if (requestedAt > now) requestedAt = now > deliveredAt ? now : deliveredAt;
                if (requestedAt < deliveredAt) requestedAt = deliveredAt;

                DateTime? resolvedAt = resolved
                    ? requestedAt.AddDays(rng.Next(1, 3))
                    : null;
                if (resolvedAt.HasValue && resolvedAt.Value > now)
                    resolvedAt = now > requestedAt ? now : requestedAt;

                long refundAmount = 0;
                if (refunded)
                {
                    var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);
                    refundAmount = OrderMath.RefundAmount(item.UnitPrice, 1, order.Total, goodsPaidTotal);
                }

                var request = new ReturnRequest
                {
                    OrderId = order.Id,
                    UserId = order.UserId!,
                    Items = new List<ReturnRequestItem>
                    {
                        new() { OrderItemId = item.Id, Quantity = 1 }
                    },
                    Reason = ReturnReasons[i % ReturnReasons.Length],
                    RefundAmount = refundAmount,
                    Status = status,
                    AdminNote = resolved ? ReturnNotes[i % ReturnNotes.Length] : null,
                    ResolvedBy = resolved ? adminName : null,
                    RequestedAt = requestedAt,
                    ResolvedAt = resolvedAt,
                    CompletedAt = status == ReturnStatus.Completed ? resolvedAt : null,
                    CompletedBy = status == ReturnStatus.Completed ? adminName : null,
                    RefundMethod = status == ReturnStatus.Completed ? "Chuyển khoản" : null
                };
                db.ReturnRequests.Add(request);
                if (!refunded) continue;

                await db.SaveChangesAsync(); // lấy ReturnRequest.Id cho ReferenceId + ledger

                var goodsPaid = OrderMath.GoodsPaidTotal(order);
                var requestRef = $"Return#{request.Id}";
                order.RefundedAmount = Math.Min(goodsPaid, order.RefundedAmount + refundAmount);
                item.ReturnedQuantity = Math.Min(item.Quantity, item.ReturnedQuantity + 1);
                if (order.PaymentStatus == PaymentStatus.Paid && OrderMath.IsFullyRefunded(order))
                    order.PaymentStatus = PaymentStatus.Refunded;

                // Thu hồi điểm theo tỷ lệ hoàn + ghi ledger PointsTransaction.
                if (order.PointsEarned > 0 && goodsPaid > 0 && refundAmount > 0 && order.User is not null)
                {
                    var revoke = OrderMath.RevokePoints(order.PointsEarned, refundAmount, goodsPaid);
                    if (revoke > 0)
                    {
                        var mutation = await points.RevokeForReturnAsync(
                            order.User, revoke, order, request.Id, adminName);
                        if (mutation is not null)
                            request.PointsRevoked = revoke;
                    }
                }

                // Hoàn kho + StockLog CancelReturn thật (idempotent theo Return#id).
                await stock.ReturnItemsAsync(
                    item.ProductId, item.VariantId ?? 0, 1, requestRef,
                    $"Duyệt đổi trả #{request.Id} (đơn #{order.Id})", adminName, adminId);

                // Timeline đơn: ghi dấu RMA như ReturnsController.Approve (RMA-007) trong cùng transaction.
                var performedBy = adminName.Length > 100 ? adminName[..100] : adminName;
                var syncNote = OrderMath.IsFullyRefunded(order)
                    ? $"Đổi trả #{request.Id} đã duyệt: hoàn {refundAmount:N0}₫ (lũy kế {order.RefundedAmount:N0}₫, toàn bộ giá trị hàng)."
                    : $"Đổi trả #{request.Id} đã duyệt: hoàn {refundAmount:N0}₫ (lũy kế {order.RefundedAmount:N0}₫).";
                if (syncNote.Length > 500) syncNote = syncNote[..500];
                db.OrderLogs.Add(new OrderLog
                {
                    OrderId = order.Id,
                    OldStatus = order.Status,
                    NewStatus = order.Status,
                    PerformedBy = performedBy,
                    UserId = adminId,
                    Timestamp = resolvedAt ?? requestedAt,
                    Note = syncNote
                });
            }

            await db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();
        }
        catch
        {
            if (tx is not null) await tx.RollbackAsync();
            throw;
        }
    }

    private static async Task EnsureReviewsAsync(AppDbContext db, List<AppUser> users)
    {
        var demoIds = users.Select(u => u.Id).ToList();
        if (await db.Reviews.AnyAsync(r => demoIds.Contains(r.UserId))) return;

        var orders = await db.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.UserId != null && demoIds.Contains(o.UserId))
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync();
        if (orders.Count == 0) return;

        var reviewed = (await db.Reviews.Select(r => new { r.UserId, r.ProductId }).ToListAsync())
            .Select(r => (r.UserId, r.ProductId))
            .ToHashSet();
        var rng = new Random(20261115);
        var created = 0;
        var pendingCount = 0;

        foreach (var user in users.Take(40))
        {
            var userOrders = orders.Where(o => o.UserId == user.Id).ToList();
            if (userOrders.Count == 0) continue;

            var candidates = userOrders
                .SelectMany(o => o.OrderItems.Select(i => (Order: o, Item: i)))
                .GroupBy(x => x.Item.ProductId)
                .Select(g => g.OrderByDescending(x => x.Order.OrderDate).First())
                .OrderBy(_ => rng.Next())
                .Take(3);

            foreach (var candidate in candidates)
            {
                if (created >= 90) break;
                if (!reviewed.Add((user.Id, candidate.Item.ProductId))) continue;

                var rating = rng.Next(100) switch
                {
                    < 55 => 5,
                    < 85 => 4,
                    < 95 => 3,
                    _ => 2
                };
                var approved = rng.Next(100) < 82;
                var createdDate = candidate.Order.OrderDate.AddDays(rng.Next(2, 16));
                if (createdDate > DateTime.UtcNow) createdDate = DateTime.UtcNow.AddDays(-rng.Next(0, 5));

                db.Reviews.Add(new Review
                {
                    UserId = user.Id,
                    ProductId = candidate.Item.ProductId,
                    Rating = rating,
                    Comment = Comments[rng.Next(Comments.Length)],
                    CreatedDate = createdDate,
                    IsApproved = approved
                });
                created++;
                if (!approved) pendingCount++;
            }
        }

        // Đảm bảo trang kiểm duyệt có vài đánh giá chờ duyệt.
        if (pendingCount < 8 && created > 0)
        {
            var toPending = await db.Reviews
                .OrderByDescending(r => r.CreatedDate)
                .Take(Math.Max(0, 8 - pendingCount))
                .ToListAsync();
            foreach (var review in toPending) review.IsApproved = false;
        }

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Đảm bảo mọi sản phẩm đều có ít nhất một đánh giá đã duyệt để card/detail
    /// không bị trống sao trong dữ liệu demo.
    /// </summary>
    private static async Task EnsureReviewCoverageAsync(AppDbContext db, List<AppUser> users)
    {
        var approvedProductIds = await db.Reviews
            .Where(r => r.IsApproved)
            .Select(r => r.ProductId)
            .Distinct()
            .ToListAsync();
        var missing = await db.Products
            .Where(p => !approvedProductIds.Contains(p.Id))
            .Select(p => p.Id)
            .ToListAsync();
        if (missing.Count == 0) return;

        var existing = (await db.Reviews.Select(r => new { r.UserId, r.ProductId }).ToListAsync())
            .Select(r => (r.UserId, r.ProductId))
            .ToHashSet();
        var reviewers = users.Take(40).ToList();
        if (reviewers.Count == 0) return;

        var rng = new Random(20261119);
        foreach (var productId in missing)
        {
            for (var k = 0; k < 2; k++)
            {
                var reviewer = reviewers[rng.Next(reviewers.Count)];
                var unique = false;
                for (var tries = 0; tries < 6 && !unique; tries++)
                {
                    unique = existing.Add((reviewer.Id, productId));
                    if (!unique) reviewer = reviewers[rng.Next(reviewers.Count)];
                }
                if (!unique) continue;

                db.Reviews.Add(new Review
                {
                    UserId = reviewer.Id,
                    ProductId = productId,
                    Rating = rng.Next(100) < 70 ? 5 : 4,
                    Comment = Comments[rng.Next(Comments.Length)],
                    CreatedDate = DateTime.UtcNow.AddDays(-rng.Next(10, 150)),
                    IsApproved = true
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureSubscribersAsync(AppDbContext db)
    {
        var existing = await db.Subscribers.Select(s => s.Email).ToListAsync();
        var set = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rng = new Random(20261116);
        var added = 0;

        for (var i = 0; i < SubscriberEmails.Length; i++)
        {
            if (!set.Add(SubscriberEmails[i])) continue;
            db.Subscribers.Add(new Subscriber
            {
                Email = SubscriberEmails[i],
                SubscribedDate = DateTime.UtcNow.AddDays(-rng.Next(5, 200)),
                IsActive = i % 6 != 5
            });
            added++;
        }

        if (added > 0) await db.SaveChangesAsync();
    }

    private static async Task EnsurePurchaseOrdersAsync(AppDbContext db)
    {
        if (await db.PurchaseOrders.CountAsync() >= 4) return;

        var products = await db.Products.Include(p => p.Variants).OrderByDescending(p => p.Price).Take(12).ToListAsync();
        if (products.Count < 3) return;

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;
        var rng = new Random(20261117);

        var plans = new[]
        {
            (Supplier: "Sony Việt Nam", Status: PurchaseOrderStatus.Completed, Note: "Nhập flagship tai nghe chống ồn", Days: 24),
            (Supplier: "Apple Authorized Distributor", Status: PurchaseOrderStatus.Draft, Note: "Chờ duyệt đợt AirPods tháng này", Days: 3),
            (Supplier: "Sennheiser Distribution", Status: PurchaseOrderStatus.Completed, Note: "Bổ sung hàng audiophile", Days: 45)
        };

        for (var i = 0; i < plans.Length; i++)
        {
            var plan = plans[i];
            var chosen = products.Skip(i * 2).Take(2).ToList();
            if (chosen.Count == 0) chosen = products.Take(2).ToList();

            var po = new PurchaseOrder
            {
                SupplierName = plan.Supplier,
                Status = plan.Status,
                Note = plan.Note,
                CreatedBy = adminName,
                CreatedById = adminId,
                CreatedAt = DateTime.UtcNow.AddDays(-plan.Days),
                CompletedAt = plan.Status == PurchaseOrderStatus.Completed
                    ? DateTime.UtcNow.AddDays(-plan.Days).AddHours(rng.Next(2, 8))
                    : null
            };

            foreach (var product in chosen)
            {
                var qty = rng.Next(5, 25);
                var cost = (long)(product.Price * (0.58 + rng.NextDouble() * 0.12));
                var variant = product.Variants.OrderBy(v => v.Id).FirstOrDefault();
                po.Items.Add(new PurchaseOrderItem
                {
                    ProductId = product.Id,
                    VariantId = variant?.Id,
                    Quantity = qty,
                    CostPrice = cost
                });
                po.TotalQty += qty;
                po.TotalCost += qty * cost;
            }

            db.PurchaseOrders.Add(po);
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureStockLogsAsync(AppDbContext db)
    {
        // Marker của seeder demo để không chèn lặp sau mỗi lần restart.
        if (await db.StockLogs.AnyAsync(s =>
                s.Note == "Xuất kho theo đơn hàng." ||
                s.Note == "Kiểm kê định kỳ: điều chỉnh +2."))
            return;

        var current = await db.StockLogs.CountAsync();
        if (current >= 25) return;

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;

        // Không bịa Sale log trùng cho đơn demo nữa — EnsureOrdersAsync đã trừ kho và ghi
        // StockLog Sale thật. Chỉ thêm điều chỉnh kiểm kê qua StockService để tồn kho và
        // OldStock/NewStock khớp nhau.
        var products = await db.Products
            .Include(p => p.Variants)
            .OrderBy(p => p.Id)
            .Take(2)
            .ToListAsync();
        if (products.Count == 0) return;

        var stock = new StockService(db);
        var first = products[0];
        if (first.Variants.Count > 0)
        {
            var variant = first.Variants.OrderBy(x => x.Id).First();
            await stock.AdjustAsync(first.Id, variant.Id, variant.Stock + 2, adminName, adminId,
                "Kiểm kê định kỳ: điều chỉnh +2.");
        }
        else
        {
            await stock.AdjustAsync(first.Id, 0, first.Stock + 2, adminName, adminId,
                "Kiểm kê định kỳ: điều chỉnh +2.");
        }

        if (products.Count > 1)
        {
            var second = products[1];
            if (second.Variants.Count > 0)
            {
                var variant = second.Variants.OrderBy(x => x.Id).First();
                if (variant.Stock > 0)
                    await stock.AdjustAsync(second.Id, variant.Id, variant.Stock - 1, adminName, adminId,
                        "Hàng trưng bày bị xước, chuyển khỏi kho bán.");
            }
            else if (second.Stock > 0)
            {
                await stock.AdjustAsync(second.Id, 0, second.Stock - 1, adminName, adminId,
                    "Hàng trưng bày bị xước, chuyển khỏi kho bán.");
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureChatAsync(AppDbContext db, List<AppUser> users)
    {
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        if (admin is null)
            throw new InvalidOperationException("DemoDataSeeder.EnsureChatAsync requires the seeded admin@tainghe.vn account so admin chat replies satisfy ChatMessages.SenderId FK.");
        var adminName = admin.FullName;
        var adminId = admin.Id;
        var roomUsers = users.Take(4).ToList();
        if (roomUsers.Count == 0) return;
        var now = DateTime.UtcNow;

        var scripts = new[]
        {
            new[]
            {
                ("Shop ơi, Sony WH-1000XM5 còn hàng màu đen không ạ?", false),
                ("Dạ còn ạ, bên em còn 24 chiếc. Anh/chị cần tư vấn thêm không ạ?", true),
                ("Tai nghe này bảo hành bao lâu vậy shop?", false),
                ("Bảo hành 12 tháng chính hãng, đổi trả 7 ngày nếu lỗi ạ.", true),
                ("Mình đặt hôm nay thì mấy ngày nhận được?", false)
            },
            new[]
            {
                ("Bên mình có bán eartips size L cho AirPods Pro 2 không?", false),
                ("Dạ có ạ, shop còn SpinFit và Comply. Anh/chị đang dùng size nào ạ?", true),
                ("Mình đang dùng size M, muốn thử size L xem có êm hơn không.", false),
                ("Dạ anh/chị ghé shop hoặc đặt online, bên em hỗ trợ đổi size trong 7 ngày ạ.", true),
                ("Ok để mình đặt luôn.", false)
            },
            new[]
            {
                ("Đơn #35 của mình đã giao chưa shop?", false),
                ("Dạ đơn đã bàn giao cho đơn vị vận chuyển, dự kiến chiều nay giao ạ.", true),
                ("Cảm ơn shop, mình nhận được rồi. Tai nghe nghe rất ổn.", false)
            },
            new[]
            {
                ("Shop tư vấn giúp mình tai nghe chống ồn dưới 5 triệu với ạ.", false),
                ("Dạ anh/chị tham khảo Soundcore Liberty 4 Pro hoặc EarFun Air Pro 4 ạ.", true),
                ("Con nào pin lâu hơn ạ?", false),
                ("EarFun Air Pro 4 pin khoảng 9 giờ, kèm case thì 32 giờ ạ.", true),
                ("Để mình xem thêm rồi chốt, cảm ơn shop.", false)
            }
        };

        // Marker idempotent theo từng phòng (RoomId = UserId khách demo): chỉ seed script
        // khi phòng chưa có tin nhắn nào, nên restart Development không nhân bản lịch sử và
        // không ghép hội thoại mẫu đè lên hội thoại thật đã có.
        var roomIds = roomUsers.Select(u => u.Id).ToList();
        var roomsWithHistory = (await db.ChatMessages
                .Where(c => roomIds.Contains(c.RoomId))
                .Select(c => c.RoomId)
                .Distinct()
                .ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        var added = 0;
        for (var room = 0; room < roomUsers.Count && room < scripts.Length; room++)
        {
            var user = roomUsers[room];
            if (roomsWithHistory.Contains(user.Id)) continue;

            var script = scripts[room];
            for (var m = 0; m < script.Length; m++)
            {
                var (message, fromAdmin) = script[m];
                db.ChatMessages.Add(new ChatMessage
                {
                    RoomId = user.Id,
                    SenderId = fromAdmin ? adminId : user.Id,
                    SenderName = fromAdmin ? adminName : user.FullName,
                    IsFromAdmin = fromAdmin,
                    Message = message,
                    IsRead = fromAdmin,
                    SentAt = now.AddDays(-room - 1).AddMinutes(m * 4)
                });
                added++;
            }
        }

        if (added > 0) await db.SaveChangesAsync();
    }

    private static async Task EnsureWishlistAndCartsAsync(AppDbContext db, List<AppUser> users)
    {
        var products = await db.Products.Include(p => p.Variants).OrderBy(p => p.Id).ToListAsync();
        if (products.Count == 0) return;

        var rng = new Random(20261118);
        var demoIds = users.Select(u => u.Id).ToList();

        var wishlistOwners = await db.WishlistItems
            .Where(w => demoIds.Contains(w.UserId))
            .Select(w => w.UserId)
            .Distinct()
            .ToListAsync();
        var wishlistSet = wishlistOwners.ToHashSet();

        foreach (var user in users.Take(12))
        {
            if (wishlistSet.Contains(user.Id)) continue;
            var picked = products.OrderBy(_ => rng.Next()).Take(rng.Next(2, 5)).ToList();
            foreach (var product in picked)
            {
                db.WishlistItems.Add(new WishlistItem
                {
                    UserId = user.Id,
                    ProductId = product.Id,
                    AddedDate = DateTime.UtcNow.AddDays(-rng.Next(0, 30))
                });
            }
        }

        var cartOwners = await db.UserCarts
            .Where(c => demoIds.Contains(c.UserId))
            .Select(c => c.UserId)
            .Distinct()
            .ToListAsync();
        var cartSet = cartOwners.ToHashSet();

        foreach (var user in users.Skip(12).Take(8))
        {
            if (cartSet.Contains(user.Id)) continue;
            var cart = new UserCart
            {
                UserId = user.Id,
                UpdatedDate = DateTime.UtcNow.AddDays(-rng.Next(0, 5))
            };

            foreach (var product in products.OrderBy(_ => rng.Next()).Take(rng.Next(1, 4)))
            {
                var variant = product.Variants.Where(v => v.Stock > 0).OrderBy(_ => rng.Next()).FirstOrDefault();
                cart.Items.Add(new UserCartItem
                {
                    ProductId = product.Id,
                    VariantId = variant?.Id ?? 0,
                    Quantity = rng.Next(1, 3),
                    AddedDate = DateTime.UtcNow.AddDays(-rng.Next(0, 5))
                });
            }
            db.UserCarts.Add(cart);
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureBannersAsync(AppDbContext db)
    {
        if (await db.Banners.CountAsync() >= 6) return;

        var products = await db.Products.OrderBy(p => p.Id).ToListAsync();
        if (products.Count == 0) return;

        var pick = products.FirstOrDefault(p => p.Name == "Sony WH-1000XM5") ?? products[0];
        var pick2 = products.FirstOrDefault(p => p.Name == "Apple AirPods Pro 2") ?? products[^1];
        var pick3 = products.FirstOrDefault(p => p.Name == "Hộp Đựng Tai Nghe Chống Sốc") ?? products[Math.Min(5, products.Count - 1)];

        var localToday = DateTime.UtcNow.UtcToStoreLocal().Date;
        var banners = new[]
        {
            new Banner
            {
                Title = "Sony WH-1000XM5 — chống ồn đỉnh cao",
                Subtitle = "Giảm thêm khi thanh toán online. Bảo hành 12 tháng chính hãng.",
                ImageUrl = pick.ImageUrl,
                LinkUrl = $"/Products/Details/{pick.Id}",
                IsActive = true,
                SortOrder = 10,
                StartDate = localToday.AddDays(-10).StoreDateStartUtc(),
                EndDate = localToday.AddDays(45).StoreDateEndUtc()
            },
            new Banner
            {
                Title = "AirPods Pro 2 — trong trẻo từng nốt",
                Subtitle = "Kết nối nhanh, chống ồn thích ứng, miễn phí giao hàng.",
                ImageUrl = pick2.ImageUrl,
                LinkUrl = $"/Products/Details/{pick2.Id}",
                IsActive = true,
                SortOrder = 11,
                StartDate = localToday.AddDays(-7).StoreDateStartUtc(),
                EndDate = localToday.AddDays(30).StoreDateEndUtc()
            },
            new Banner
            {
                Title = "Phụ kiện tai nghe dưới 500K",
                Subtitle = "Eartips, case, dây thay thế — đồng giá dễ chọn.",
                ImageUrl = pick3.ImageUrl,
                LinkUrl = "/Products?sort=price_asc",
                IsActive = true,
                SortOrder = 12,
                StartDate = localToday.AddDays(-5).StoreDateStartUtc(),
                EndDate = localToday.AddDays(60).StoreDateEndUtc()
            }
        };

        db.Banners.AddRange(banners);
        await db.SaveChangesAsync();
    }

    private static async Task EnsureCouponsAsync(AppDbContext db)
    {
        var existing = await db.Coupons.Select(c => c.Code).ToListAsync();
        var set = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var plans = new[]
        {
            (Code: "AUDIO15", Percent: 15, Min: 2_000_000L, MaxUsage: 100, ExpiryDays: 60),
            (Code: "GAMING10", Percent: 10, Min: 1_500_000L, MaxUsage: 50, ExpiryDays: 45),
            (Code: "COMBO20", Percent: 20, Min: 5_000_000L, MaxUsage: 30, ExpiryDays: 90),
            (Code: "NEWBIE5", Percent: 5, Min: 0L, MaxUsage: 0, ExpiryDays: 120)
        };

        var localToday = DateTime.UtcNow.UtcToStoreLocal().Date;
        var added = 0;
        foreach (var plan in plans)
        {
            if (!set.Add(plan.Code)) continue;
            db.Coupons.Add(new Coupon
            {
                Code = plan.Code,
                DiscountPercent = plan.Percent,
                MinOrderAmount = plan.Min,
                MaxUsage = plan.MaxUsage,
                // ISSUE-DB-018: bắt đầu 0; TimesUsed được derive từ orders demo sau khi tạo.
                TimesUsed = 0,
                ExpiryDate = localToday.AddDays(plan.ExpiryDays).StoreDateEndUtc(),
                IsActive = true
            });
            added++;
        }

        if (added > 0) await db.SaveChangesAsync();
    }

    private static async Task EnsureAuditLogsAsync(AppDbContext db)
    {
        // IP demo đóng vai trò marker idempotent.
        if (await db.AuditLogs.AnyAsync(a => a.IpAddress == "113.161.74.21")) return;
        if (await db.AuditLogs.CountAsync() >= 20) return;

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;
        var orders = await db.Orders.OrderByDescending(o => o.Id).Take(5).ToListAsync();
        var products = await db.Products.OrderByDescending(p => p.Id).Take(5).ToListAsync();
        var now = DateTime.UtcNow;
        var added = 0;

        for (var i = 0; i < orders.Count && i < 3; i++)
        {
            var order = orders[i];
            db.AuditLogs.Add(new AuditLog
            {
                Action = "StatusChange",
                EntityName = "Order",
                EntityId = order.Id.ToString(),
                OldValuesJson = """{"Status":"Confirmed"}""",
                NewValuesJson = $$"""{"Status":"{{order.Status}}"}""",
                UserId = adminId,
                UserName = adminName,
                IpAddress = "113.161.74.21",
                Timestamp = now.AddDays(-(i + 2)).AddHours(-i)
            });
            added++;
        }

        for (var i = 0; i < products.Count && added < 10; i++)
        {
            var product = products[i];
            db.AuditLogs.Add(new AuditLog
            {
                Action = i % 2 == 0 ? "Update" : "Create",
                EntityName = "Product",
                EntityId = product.Id.ToString(),
                OldValuesJson = i % 2 == 0 ? $$"""{"Price":{{product.Price}},"Stock":{{product.Stock + 2}}}""" : null,
                NewValuesJson = $$"""{"Name":"{{product.Name}}","Price":{{product.Price}},"Stock":{{product.Stock}}}""",
                UserId = adminId,
                UserName = adminName,
                IpAddress = i % 2 == 0 ? "113.161.74.21" : "27.72.100.18",
                Timestamp = now.AddDays(-(i + 1)).AddMinutes(-15 * i)
            });
            added++;
        }

        db.AuditLogs.Add(new AuditLog
        {
            Action = "Import",
            EntityName = "PurchaseOrder",
            EntityId = "3",
            NewValuesJson = """{"Supplier":"Sony Việt Nam","TotalQty":42}""",
            UserId = adminId,
            UserName = adminName,
            IpAddress = "113.161.74.21",
            Timestamp = now.AddDays(-3).AddHours(-2)
        });
        added++;

        db.AuditLogs.Add(new AuditLog
        {
            Action = "Update",
            EntityName = "Coupon",
            EntityId = "1",
            OldValuesJson = """{"DiscountPercent":10,"IsActive":true}""",
            NewValuesJson = """{"DiscountPercent":15,"IsActive":true}""",
            UserId = adminId,
            UserName = adminName,
            IpAddress = "113.161.74.21",
            Timestamp = now.AddDays(-2).AddHours(-5)
        });

        await db.SaveChangesAsync();
    }
}
