using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;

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

    private static readonly string[] Provinces =
    {
        "TP. Hồ Chí Minh", "Hà Nội", "Đà Nẵng", "Hải Phòng", "Cần Thơ",
        "Bình Dương", "Đồng Nai", "Khánh Hòa", "Thừa Thiên Huế", "Nghệ An"
    };

    private static readonly string[] Districts =
    {
        "Quận 1", "Quận 3", "Quận 7", "Bình Thạnh", "Tân Bình",
        "Cầu Giấy", "Đống Đa", "Hải Châu", "Lê Chân", "Ninh Kiều"
    };

    private static readonly string[] Wards =
    {
        "Phường Bến Nghé", "Phường 6", "Phường Tân Định", "Phường 25", "Phường 13",
        "Phường Dịch Vọng", "Phường Láng Hạ", "Phường Thạch Thang", "Phường Mê Linh", "Phường An Hội"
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

        // Coupon trước để đơn demo có mã hợp lệ.
        await EnsureCouponsAsync(db);
        var users = await EnsureDemoUsersAsync(userManager, db);
        await EnsureAddressesAsync(db, users);
        await EnsureOrdersAsync(db, userManager, users);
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

            db.UserAddresses.Add(new UserAddress
            {
                UserId = user.Id,
                ReceiverName = user.FullName,
                Phone = user.PhoneNumber ?? PhoneFor(i),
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
                    Phone = user.PhoneNumber ?? PhoneFor(i),
                    Province = "TP. Hồ Chí Minh",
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
            .Where(c => c.IsActive && (c.ExpiryDate == null || c.ExpiryDate > DateTime.UtcNow))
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

        var orders = new List<Order>(100);
        var couponUse = new Dictionary<int, int>();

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
            order.ShippingPhone = address?.Phone ?? user.PhoneNumber ?? PhoneFor(0);
            order.ShippingAddress = address?.FullAddress ?? user.Address ?? "TP. Hồ Chí Minh";

            var itemCount = rng.Next(1, 4);
            var picked = new HashSet<int>();
            long subtotal = 0;

            for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
            {
                var product = products[rng.Next(products.Count)];
                if (!picked.Add(product.Id))
                {
                    product = products.FirstOrDefault(p => !picked.Contains(p.Id));
                    if (product is null) break;
                    picked.Add(product.Id);
                }

                var quantity = rng.Next(100) < 75 ? 1 : 2;
                var variant = product.Variants
                    .Where(v => v.Stock > 0)
                    .OrderBy(_ => rng.Next())
                    .FirstOrDefault();

                var unitPrice = variant is null ? product.CurrentPrice : variant.EffectivePrice;
                var variantId = variant?.Id ?? 0;
                var variantInfo = variant is null ? null : $"{variant.Color} - {variant.OptionName}";

                order.OrderItems.Add(new OrderItem
                {
                    ProductId = product.Id,
                    VariantId = variantId,
                    VariantInfo = variantInfo,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                });
                subtotal += unitPrice * quantity;
            }

            if (order.OrderItems.Count == 0) continue;

            var membershipPct = user.DiscountPercent;
            var coupon = rng.Next(100) < 25
                ? coupons.Where(c => c.MinOrderAmount <= subtotal).OrderBy(_ => rng.Next()).FirstOrDefault()
                : null;

            var membershipAmount = subtotal * membershipPct / 100;
            var couponPct = coupon?.DiscountPercent ?? 0;
            var couponAmount = subtotal * couponPct / 100;
            var grandTotal = Math.Max(0, subtotal - membershipAmount - couponAmount);

            order.Total = subtotal;
            order.DiscountedTotal = grandTotal;
            order.DiscountPercent = membershipPct;
            order.CouponCode = coupon?.Code;
            order.CouponDiscountPercent = couponPct;
            order.PointsEarned = (int)(grandTotal / 10_000);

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

            if (coupon is not null)
                couponUse[coupon.Id] = couponUse.GetValueOrDefault(coupon.Id) + 1;

            AddOrderLogs(order, adminName, adminId, rng);
            orders.Add(order);
        }

        db.Orders.AddRange(orders);
        await db.SaveChangesAsync();

        foreach (var (couponId, used) in couponUse)
        {
            var coupon = coupons.First(c => c.Id == couponId);
            coupon.TimesUsed += used;
        }
        await db.SaveChangesAsync();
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
        var orders = await db.Orders
            .Include(o => o.OrderItems)
            .Include(o => o.User)
            .Where(o => o.Status == OrderStatus.Delivered && !usedOrderIds.Contains(o.Id))
            .OrderByDescending(o => o.OrderDate)
            .Take(5)
            .ToListAsync();
        if (orders.Count == 0) return;

        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var rng = new Random(20261114);
        var statuses = new[]
        {
            ReturnStatus.Pending, ReturnStatus.Pending, ReturnStatus.Approved,
            ReturnStatus.Rejected, ReturnStatus.Completed
        };

        for (var i = 0; i < orders.Count; i++)
        {
            var order = orders[i];
            var item = order.OrderItems.FirstOrDefault();
            if (item is null || string.IsNullOrEmpty(order.UserId)) continue;

            var requestedAt = order.OrderDate.AddDays(rng.Next(3, 7));
            if (requestedAt > DateTime.UtcNow) requestedAt = DateTime.UtcNow.AddDays(-1);

            var status = statuses[i % statuses.Length];
            var resolved = status is ReturnStatus.Approved or ReturnStatus.Rejected or ReturnStatus.Completed;
            var refunded = status is ReturnStatus.Approved or ReturnStatus.Completed;
            var refundAmount = refunded ? item.UnitPrice : 0;

            if (refunded)
            {
                var goodsPaidTotal = OrderMath.GoodsPaidTotal(order);
                order.RefundedAmount = Math.Min(goodsPaidTotal, order.RefundedAmount + refundAmount);
                item.ReturnedQuantity = Math.Min(item.Quantity, item.ReturnedQuantity + 1);
                if (order.PaymentStatus == PaymentStatus.Paid && goodsPaidTotal > 0 && order.RefundedAmount >= goodsPaidTotal)
                    order.PaymentStatus = PaymentStatus.Refunded;
            }

            db.ReturnRequests.Add(new ReturnRequest
            {
                OrderId = order.Id,
                UserId = order.UserId,
                ItemsJson = JsonSerializer.Serialize(new[] { new { OrderItemId = item.Id, Quantity = 1 } }),
                Reason = ReturnReasons[i % ReturnReasons.Length],
                RefundAmount = refundAmount,
                Status = status,
                AdminNote = resolved ? ReturnNotes[i % ReturnNotes.Length] : null,
                ResolvedBy = resolved ? adminName : null,
                RequestedAt = requestedAt,
                ResolvedAt = resolved ? requestedAt.AddDays(rng.Next(1, 3)) : null
            });
        }

        await db.SaveChangesAsync();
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
                    VariantId = variant?.Id ?? 0,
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

        var delivered = await db.Orders
            .Include(o => o.OrderItems)
            .Where(o => o.Status == OrderStatus.Delivered)
            .OrderByDescending(o => o.OrderDate)
            .Take(10)
            .ToListAsync();

        var products = await db.Products.OrderBy(p => p.Id).Take(8).ToListAsync();
        var added = 0;

        foreach (var order in delivered)
        {
            foreach (var item in order.OrderItems.Take(1))
            {
                var product = products.FirstOrDefault(p => p.Id == item.ProductId);
                if (product is null) continue;
                db.StockLogs.Add(new StockLog
                {
                    ProductId = product.Id,
                    VariantId = item.VariantId > 0 ? item.VariantId : null,
                    ChangeQty = -item.Quantity,
                    OldStock = product.Stock + item.Quantity,
                    NewStock = product.Stock,
                    Type = StockChangeType.Sale,
                    ReferenceId = $"Order#{order.Id}",
                    PerformedBy = "Hệ thống",
                    Note = "Xuất kho theo đơn hàng.",
                    CreatedAt = order.OrderDate
                });
                added++;
                if (added >= 8) break;
            }
            if (added >= 8) break;
        }

        if (products.Count > 0)
        {
            db.StockLogs.Add(new StockLog
            {
                ProductId = products[0].Id,
                ChangeQty = 2,
                OldStock = products[0].Stock,
                NewStock = products[0].Stock + 2,
                Type = StockChangeType.Adjust,
                PerformedBy = adminName,
                UserId = adminId,
                Note = "Kiểm kê định kỳ: điều chỉnh +2.",
                CreatedAt = DateTime.UtcNow.AddDays(-6)
            });
            if (products.Count > 1)
            {
                db.StockLogs.Add(new StockLog
                {
                    ProductId = products[1].Id,
                    ChangeQty = -1,
                    OldStock = products[1].Stock + 1,
                    NewStock = products[1].Stock,
                    Type = StockChangeType.Adjust,
                    PerformedBy = adminName,
                    UserId = adminId,
                    Note = "Hàng trưng bày bị xước, chuyển khỏi kho bán.",
                    CreatedAt = DateTime.UtcNow.AddDays(-4)
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureChatAsync(AppDbContext db, List<AppUser> users)
    {
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id ?? "";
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
                StartDate = DateTime.UtcNow.AddDays(-10),
                EndDate = DateTime.UtcNow.AddDays(45)
            },
            new Banner
            {
                Title = "AirPods Pro 2 — trong trẻo từng nốt",
                Subtitle = "Kết nối nhanh, chống ồn thích ứng, miễn phí giao hàng.",
                ImageUrl = pick2.ImageUrl,
                LinkUrl = $"/Products/Details/{pick2.Id}",
                IsActive = true,
                SortOrder = 11,
                StartDate = DateTime.UtcNow.AddDays(-7),
                EndDate = DateTime.UtcNow.AddDays(30)
            },
            new Banner
            {
                Title = "Phụ kiện tai nghe dưới 500K",
                Subtitle = "Eartips, case, dây thay thế — đồng giá dễ chọn.",
                ImageUrl = pick3.ImageUrl,
                LinkUrl = "/Products?sort=price_asc",
                IsActive = true,
                SortOrder = 12,
                StartDate = DateTime.UtcNow.AddDays(-5),
                EndDate = DateTime.UtcNow.AddDays(60)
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
            (Code: "AUDIO15", Percent: 15, Min: 2_000_000L, MaxUsage: 100, ExpiryDays: 60, Used: 12),
            (Code: "GAMING10", Percent: 10, Min: 1_500_000L, MaxUsage: 50, ExpiryDays: 45, Used: 7),
            (Code: "COMBO20", Percent: 20, Min: 5_000_000L, MaxUsage: 30, ExpiryDays: 90, Used: 4),
            (Code: "NEWBIE5", Percent: 5, Min: 0L, MaxUsage: 0, ExpiryDays: 120, Used: 23)
        };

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
                TimesUsed = plan.Used,
                ExpiryDate = DateTime.UtcNow.AddDays(plan.ExpiryDays),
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
