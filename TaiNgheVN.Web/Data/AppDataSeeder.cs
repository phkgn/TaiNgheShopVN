using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Data;

public static class AppDataSeeder
{
    public static async Task SeedAsync(IServiceProvider serviceProvider)
    {
        var roleManager = serviceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var userManager = serviceProvider.GetRequiredService<UserManager<AppUser>>();
        var db = serviceProvider.GetRequiredService<AppDbContext>();
        var env = serviceProvider.GetRequiredService<IWebHostEnvironment>();
        var config = serviceProvider.GetRequiredService<IConfiguration>();

        // Create roles
        string[] roles = { "Admin", "Manager", "Customer" };
        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
            {
                await roleManager.CreateAsync(new IdentityRole(role));
            }
        }

        // ── Migrate existing "User" role → "Customer" ──
        if (await roleManager.RoleExistsAsync("User"))
        {
            var usersInOldRole = await userManager.GetUsersInRoleAsync("User");
            foreach (var u in usersInOldRole)
            {
                await userManager.RemoveFromRoleAsync(u, "User");
                if (!await userManager.IsInRoleAsync(u, "Customer"))
                    await userManager.AddToRoleAsync(u, "Customer");
            }
            await roleManager.DeleteAsync((await roleManager.FindByNameAsync("User"))!);
        }

        // Seed Admin — Development dùng mật khẩu demo; môi trường khác bắt buộc cấu hình
        // Seed:AdminPassword (env Seed__AdminPassword), không bao giờ seed mật khẩu mặc định.
        const string adminEmail = "admin@tainghe.vn";
        if (await userManager.FindByEmailAsync(adminEmail) is null)
        {
            var adminPassword = env.IsDevelopment() ? "Admin@123" : config["Seed:AdminPassword"];
            if (!string.IsNullOrWhiteSpace(adminPassword))
            {
                var storeOpts = config.GetSection(TaiNgheVN.Core.Models.StoreOptions.SectionName).Get<TaiNgheVN.Core.Models.StoreOptions>() ?? new TaiNgheVN.Core.Models.StoreOptions();
                var admin = new AppUser
                {
                    UserName = adminEmail,
                    Email = adminEmail,
                    FullName = "Quản Trị Viên",
                    Address = storeOpts.FullAddress,
                    MembershipPoints = 10000,
                    EmailConfirmed = true
                };
                var result = await userManager.CreateAsync(admin, adminPassword);
                if (result.Succeeded)
                {
                    await userManager.AddToRoleAsync(admin, "Admin");
                }
            }
            else
            {
                Console.WriteLine("[SECURITY] Bỏ qua seed admin mặc định ngoài Development (đặt Seed:AdminPassword nếu cần tạo).");
            }
        }

        // Seed regular Customer with Silver membership — chỉ dùng cho demo Development
        const string userEmail = "khach@tainghe.vn";
        if (env.IsDevelopment() && await userManager.FindByEmailAsync(userEmail) is null)
        {
            var user = new AppUser
            {
                UserName = userEmail,
                Email = userEmail,
                FullName = "Nguyễn Văn Khách",
                Address = "45 Lê Lợi, Phường Võ Thị Sáu, Quận 3, TP.HCM",
                MembershipPoints = 2000,
                EmailConfirmed = true
            };
            var result = await userManager.CreateAsync(user, "User@123");
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(user, "Customer");
            }
        }

        // ──── Mở rộng catalog + gán ảnh seed: chỉ chạy ở Development hoặc khi bật Seed:EnableCatalogSeed=true ────
        // Tránh ghi đè ảnh/danh mục sản phẩm thật mỗi lần restart Production.
        if (env.IsDevelopment() || config.GetValue("Seed:EnableCatalogSeed", false))
        {
            await SeedBaselineIfEmptyAsync(db);
            await SeedExtendedCatalogAsync(db);
        }

        // ──── Migrate AppUser.Address cũ → UserAddresses mặc định (idempotent) ────
        // ISSUE-PRICING-001: parse Tỉnh/Quận/Phường theo VnLocationsService thay vì để trống,
        // đồng thời backfill các UserAddress legacy thiếu Province/District.
        await TaiNgheVN.Web.Services.LegacyAddressMigrator.MigrateAsync(
            db, serviceProvider.GetRequiredService<TaiNgheVN.Web.Services.VnLocationsService>());

        if (env.IsDevelopment() || config.GetValue("Seed:EnableCatalogSeed", false))
        {
            await SeedRealProductImagesAsync(db, serviceProvider);
            await SeedProductImagesAsync(db, serviceProvider);
        }

        await NormalizeWebpImageUrlsAsync(db, serviceProvider.GetRequiredService<IWebHostEnvironment>());

        // ──── Log mẫu & dữ liệu demo dày: TUYỆT ĐỐI chỉ chạy ở Development ────
        if (env.IsDevelopment())
        {
            await SeedSampleAdminLogsAsync(db);
            await TaiNgheVN.Web.Data.DemoDataSeeder.SeedAsync(serviceProvider);
        }
    }

    /// <summary>
    /// Fallback seed for a completely empty database after removing EF HasData from AppDbContext.
    /// Never overwrites or touches existing tables that already contain rows.
    /// </summary>
    internal static async Task SeedBaselineIfEmptyAsync(AppDbContext db)
    {
        if (!await db.Categories.AnyAsync())
        {
            db.Categories.AddRange(
                new Category { Name = "Over-ear", Description = "Tai nghe trùm đầu, âm thanh rộng, thoải mái đeo lâu.", SortOrder = 1 },
                new Category { Name = "In-ear (TWS)", Description = "Tai nghe true wireless nhỏ gọn, tiện lợi di chuyển.", SortOrder = 2 },
                new Category { Name = "Gaming", Description = "Tai nghe gaming với mic chống ồn, âm thanh vòm.", SortOrder = 3 },
                new Category { Name = "Sport", Description = "Tai nghe thể thao chống nước, ôm khít tai.", SortOrder = 4 }
            );
            await db.SaveChangesAsync();
        }

        if (!await db.Coupons.AnyAsync())
        {
            db.Coupons.AddRange(
                new Coupon { Code = "WELCOME10", DiscountPercent = 10, MinOrderAmount = 0, MaxUsage = 0, IsActive = true },
                new Coupon { Code = "VIP20", DiscountPercent = 20, MinOrderAmount = 5_000_000, MaxUsage = 50, IsActive = true },
                new Coupon { Code = "SALE15", DiscountPercent = 15, MinOrderAmount = 3_000_000, MaxUsage = 100, IsActive = true }
            );
            await db.SaveChangesAsync();
        }

        if (!await db.Banners.AnyAsync())
        {
            db.Banners.AddRange(
                new Banner { Title = "Flash Sale Mùa Hè", Subtitle = "Giảm đến 30% tai nghe cao cấp", LinkUrl = "/Products?sort=sale", IsActive = true, SortOrder = 1 },
                new Banner { Title = "Bộ Sưu Tập Gaming", Subtitle = "Tai nghe gaming đỉnh cao cho game thủ", LinkUrl = "/Products?category=3", IsActive = true, SortOrder = 2 },
                new Banner { Title = "Thành Viên Vàng", Subtitle = "Đăng ký ngay, nhận ưu đãi 10% mọi đơn hàng", LinkUrl = "/Account/Register", IsActive = true, SortOrder = 3 }
            );
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Seed log mẫu cho từng tác vụ admin: nhập kho (PO), biến động kho,
    /// kiểm toán giá/kho/trạng thái đơn. Idempotent — chỉ chạy khi chưa có log nào.
    /// </summary>
    static async Task SeedSampleAdminLogsAsync(AppDbContext db)
    {
            var now = DateTime.UtcNow;
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Email == "admin@tainghe.vn");
        var adminName = admin?.FullName ?? "Quản Trị Viên";
        var adminId = admin?.Id;

        async Task<TaiNgheVN.Core.Entities.Product?> FindProduct(string name)
            => await db.Products.Include(p => p.Variants).FirstOrDefaultAsync(p => p.Name == name);

        var k11 = await FindProduct("Fiio K11 DAC/AMP Để Bàn");
        var spinfit = await FindProduct("SpinFit CP100 Eartips");
        var xm5 = await FindProduct("Sony WH-1000XM5");
        var chu2 = await FindProduct("Moondrop Chu 2");

        // 1. Phiếu nhập (chỉ seed khi chưa có PO nào — runtime không tự tạo PO nên an toàn)
        if (!await db.PurchaseOrders.AnyAsync() && k11 is not null && spinfit is not null)
        {
            var po = new TaiNgheVN.Core.Entities.PurchaseOrder
            {
                SupplierName = "Fiio Việt Nam", Note = "Đợt nhập DAC/AMP + phụ kiện tháng này",
                Status = TaiNgheVN.Core.Entities.PurchaseOrderStatus.Completed,
                TotalQty = 60, TotalCost = 10 * 2_400_000L + 50 * 180_000L,
                CreatedBy = adminName, CreatedById = adminId,
                CreatedAt = now.AddDays(-5), CompletedAt = now.AddDays(-5).AddHours(3),
            };
            var k11Variant = k11.Variants.OrderBy(v => v.Id).FirstOrDefault();
            var spinfitVariant = spinfit.Variants.OrderBy(v => v.Id).FirstOrDefault();
            po.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = k11.Id, VariantId = k11Variant?.Id, Quantity = 10, CostPrice = 2_400_000 });
            po.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = spinfit.Id, VariantId = spinfitVariant?.Id, Quantity = 50, CostPrice = 180_000 });
            db.PurchaseOrders.Add(po);
            await db.SaveChangesAsync();
            db.StockLogs.Add(new TaiNgheVN.Core.Entities.StockLog
            {
                ProductId = k11.Id, VariantId = k11Variant?.Id,
                ChangeQty = 10, OldStock = k11Variant?.Stock ?? k11.Stock, NewStock = (k11Variant?.Stock ?? k11.Stock) + 10,
                Type = TaiNgheVN.Core.Entities.StockChangeType.Import, ReferenceId = $"PO#{po.Id}",
                PerformedBy = adminName, UserId = adminId, Note = "Nhập NCC Fiio Việt Nam", CreatedAt = po.CompletedAt!.Value
            });
            db.AuditLogs.Add(new TaiNgheVN.Core.Entities.AuditLog
            {
                Action = "Import", EntityName = "PurchaseOrder", EntityId = po.Id.ToString(),
                NewValuesJson = """{"Supplier":"Fiio Việt Nam","TotalQty":60}""",
                UserId = adminId, UserName = adminName, Timestamp = po.CompletedAt!.Value
            });

            if (chu2 is not null)
            {
                var draft = new TaiNgheVN.Core.Entities.PurchaseOrder
                {
                    SupplierName = "Moondrop Official", Note = "Chờ Admin duyệt",
                    Status = TaiNgheVN.Core.Entities.PurchaseOrderStatus.Draft,
                    TotalQty = 40, TotalCost = 40 * 380_000L,
                    CreatedBy = adminName, CreatedById = adminId, CreatedAt = now.AddDays(-1),
                };
                var chu2Variant = chu2.Variants.OrderBy(v => v.Id).FirstOrDefault();
                draft.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = chu2.Id, VariantId = chu2Variant?.Id, Quantity = 40, CostPrice = 380_000 });
                db.PurchaseOrders.Add(draft);
            }
            await db.SaveChangesAsync();
        }

        // 2. Log kiểm kê mẫu (chỉ khi chưa có log Adjust nào)
        if (xm5 is not null && !await db.StockLogs.Where(s => s.Type == TaiNgheVN.Core.Entities.StockChangeType.Adjust).AnyAsync())
        {
            db.StockLogs.Add(new TaiNgheVN.Core.Entities.StockLog
            {
                ProductId = xm5.Id, ChangeQty = -1, OldStock = xm5.Stock, NewStock = xm5.Stock - 1,
                Type = TaiNgheVN.Core.Entities.StockChangeType.Adjust,
                PerformedBy = adminName, UserId = adminId, Note = "Kiểm kê: 1 chiếc trưng bày xước", CreatedAt = now.AddDays(-2)
            });
            await db.SaveChangesAsync();
        }

        // 3. Audit mẫu theo từng tác vụ (seed từng loại còn thiếu — runtime có thật thì thôi)
        if (xm5 is not null && !await db.AuditLogs.Where(a => a.Action == "Update" && a.EntityName == "Product").AnyAsync())
        {
            db.AuditLogs.Add(new TaiNgheVN.Core.Entities.AuditLog
            {
                Action = "Update", EntityName = "Product", EntityId = xm5.Id.ToString(),
                OldValuesJson = """{"Price":8490000,"Stock":26}""",
                NewValuesJson = """{"Price":8490000,"Stock":25}""",
                UserId = adminId, UserName = adminName, Timestamp = now.AddDays(-2)
            });
            await db.SaveChangesAsync();
        }
        if (!await db.AuditLogs.Where(a => a.Action == "StatusChange").AnyAsync())
        {
            var latestOrder = await db.Orders.OrderByDescending(o => o.Id).FirstOrDefaultAsync();
            if (latestOrder is not null)
                db.AuditLogs.Add(new TaiNgheVN.Core.Entities.AuditLog
                {
                    Action = "StatusChange", EntityName = "Order", EntityId = latestOrder.Id.ToString(),
                    OldValuesJson = """{"Status":"Pending"}""",
                    NewValuesJson = """{"Status":"Confirmed"}""",
                    UserId = adminId, UserName = adminName, Timestamp = now.AddDays(-1)
                });
            await db.SaveChangesAsync();
        }
    }
    static async Task NormalizeWebpImageUrlsAsync(AppDbContext db, IWebHostEnvironment env)
    {
        if (string.IsNullOrWhiteSpace(env.WebRootPath)) return;

        string? TryResolveWebp(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("/user-uploads/", StringComparison.OrdinalIgnoreCase))
                return null;
            string? ext = null;
            if (url.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ext = ".png";
            else if (url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) ext = ".jpg";
            else if (url.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) ext = ".jpeg";
            if (ext is null) return null;

            var originalDisk = Path.Combine(env.WebRootPath, url.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(originalDisk)) return null;

            var webpUrl = url[..^ext.Length] + ".webp";
            var webpDisk = Path.Combine(env.WebRootPath, webpUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(webpDisk) ? webpUrl : null;
        }

        var changed = false;
        foreach (var p in await db.Products.Where(x => x.ImageUrl != null && x.ImageUrl.StartsWith("/user-uploads/")).ToListAsync())
        {
            if (TryResolveWebp(p.ImageUrl) is { } next) { p.ImageUrl = next; changed = true; }
        }
        foreach (var pi in await db.ProductImages.Where(x => x.ImageUrl.StartsWith("/user-uploads/")).ToListAsync())
        {
            if (TryResolveWebp(pi.ImageUrl) is { } next) { pi.ImageUrl = next; changed = true; }
        }
        foreach (var b in await db.Banners.Where(x => x.ImageUrl != null && x.ImageUrl.StartsWith("/user-uploads/")).ToListAsync())
        {
            if (TryResolveWebp(b.ImageUrl) is { } next) { b.ImageUrl = next; changed = true; }
        }
        if (changed) await db.SaveChangesAsync();
    }

    static async Task SeedRealProductImagesAsync(AppDbContext db, IServiceProvider sp)
    {
        var env = sp.GetRequiredService<IWebHostEnvironment>();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Sony WH-1000XM5"] = "p01-sony-xm5.webp",
            ["Apple AirPods Pro 2"] = "p02-airpods-pro2.webp",
            ["Samsung Galaxy Buds2 Pro"] = "p03-buds2pro.webp",
            ["SteelSeries Arctis Nova Pro"] = "p04-steelseries-nova.webp",
            ["JBL Endurance Peak 3"] = "p05-jbl-peak3.webp",
            ["Bose QuietComfort Ultra"] = "p06-bose-qcultra.webp",
            ["Sony WH-1000XM6"] = "p08-sony-xm6.webp",
            ["Sennheiser Momentum 4 Wireless"] = "p09-sennheiser-m4.webp",
            ["Bose QuietComfort Ultra Gen 2"] = "p10-bose-qcgen2.webp",
            ["Marshall Monitor III ANC"] = "p11-marshall-m3.webp",
            ["JBL Live 770NC"] = "p12-jbl-770nc.webp",
            ["Audio-Technica ATH-M50xBT2"] = "p13-ath-m50xbt2.webp",
            ["Sony ULT Wear"] = "p14-sony-ult.webp",
            ["Apple AirPods Max USB-C"] = "p15-airpods-max.webp",
            ["Sony WF-1000XM5"] = "p16-sony-wf5.webp",
            ["Technics EAH-AZ100"] = "p17-technics-az100.webp",
            ["Bose QuietComfort Earbuds II"] = "p18-bose-qcbuds.webp",
            ["Samsung Galaxy Buds3 Pro"] = "p19-buds3pro.webp",
            ["Soundcore Liberty 4 Pro"] = "p20-soundcore-l4p.webp",
            ["EarFun Air Pro 4"] = "p21-earfun-ap4.webp",
            ["JBL Live Beam 3"] = "p22-jbl-beam3.webp",
            ["Nothing Ear (a)"] = "p23-nothing-eara.webp",
            ["Moondrop Aria 2"] = "p24-moondrop-aria2.webp",
            ["Moondrop Chu 2"] = "p25-moondrop-chu2.webp",
            ["Truthear Hexa"] = "p26-truthear-hexa.webp",
            ["Simgot EW200"] = "p27-simgot-ew200.webp",
            ["7Hz Sonus"] = "p28-7hz-sonus.webp",
            ["Fiio FH3"] = "p29-fiio-fh3.webp",
            ["Tangzu Wan'er S.G"] = "p30-tangzu-waner.webp",
            ["KZ ZAX"] = "p31-kz-zax.webp",
            ["HyperX Cloud III"] = "p32-hyperx-c3.webp",
            ["Logitech G Pro X 2 Lightspeed"] = "p33-logitech-gpx2.webp",
            ["Razer BlackShark V2 Pro 2024"] = "p34-razer-bsv2.webp",
            ["Corsair Virtuoso RGB XT"] = "p35-corsair-virtuoso.webp",
            ["Shokz OpenRun Pro 2"] = "p36-shokz-orpro2.webp",
            ["JBL Reflect Aero"] = "p37-jbl-aero.webp",
            ["Fiio K11 DAC/AMP Để Bàn"] = "p39-fiio-k11.webp",
            ["Fiio KA11 Dongle DAC"] = "p40-fiio-ka11.webp",
            ["Moondrop Dawn Pro"] = "p41-moondrop-dawnpro.webp",
            ["Shanling UA2 Plus"] = "p42-shanling-ua2p.webp",
            ["Fiio BTR15 Bluetooth DAC/AMP"] = "p43-fiio-btr15.webp",
            ["iFi Zen DAC V3"] = "p44-ifi-zenv3.webp",
            ["HiBy R3 II"] = "p45-hiby-r3ii.webp",
            ["Shanling M1s"] = "p46-shanling-m1s.webp",
            ["Sony NW-A306 Walkman"] = "p47-sony-a306.webp",
            ["Fiio M11s"] = "p48-fiio-m11s.webp",
            ["SpinFit CP100 Eartips"] = "p49-spinfit-cp100.webp",
            ["Final Audio Type E Eartips"] = "p50-final-typee.webp",
            ["Comply Foam Tips T-500"] = "p51-comply-t500.webp",
            ["Dekoni Elite Velour Pads"] = "p52-dekoni-velour.webp",
            ["Brainwavz HM5 Pleather Pads"] = "p53-brainwavz-hm5.webp",
            ["Hộp Đựng Tai Nghe Chống Sốc"] = "p54-tnv-case.webp",
            ["Dây IEM Tripowin Zonie 0.78mm"] = "p55-tripowin-zonie.webp",
            ["Fiio UTWS5 APTX Module Bluetooth"] = "p56-fiio-utws5.webp",
            ["Bộ Vệ Sinh Tai Nghe 5 Món"] = "p57-tnv-clean.webp",
            ["Giá Treo Tai Nghe New Bee"] = "p58-newbee-stand.webp",
            ["Sennheiser Momentum 5 Wireless"] = "p59-sennheiser-momentum5.webp",
            ["Sennheiser Accentum Wireless"] = "p60-sennheiser-accentum.webp",
            ["Sennheiser HDB 630"] = "p61-sennheiser-hdb630.webp",
            ["JBL Live 780NC"] = "p62-jbl-live780nc.webp",
            ["Marshall Major V"] = "p63-marshall-major5.webp",
            ["Soundcore Space 2"] = "p64-soundcore-space2.webp",
            ["Beats Studio Pro USB-C"] = "p65-beats-studiopro.webp",
            ["Sony WH-CH720N"] = "p66-sony-ch720n.webp",
            ["Apple AirPods Max 2"] = "p67-airpods-max2.webp",
            ["Apple AirPods 5"] = "p68-airpods5.webp",
            ["Apple AirPods Pro 3"] = "p69-airpods-pro3.webp",
            ["Samsung Galaxy Buds4 Pro"] = "p70-buds4pro.webp",
            ["Samsung Galaxy Buds3 FE"] = "p71-buds3fe.webp",
            ["Sony WF-1000XM6"] = "p72-sony-wf1000xm6.webp",
            ["Sennheiser Momentum True Wireless 5"] = "p73-sennheiser-mtw5.webp",
            ["JBL Tour Pro 3"] = "p74-jbl-tourpro3.webp",
            ["Soundcore Liberty 5 Pro"] = "p75-soundcore-l5pro.webp",
            ["Huawei FreeBuds 7i"] = "p76-huawei-freebuds7i.webp",
            ["Xiaomi Redmi Buds 8 Pro"] = "p77-redmi-buds8pro.webp",
            ["ASUS ROG Pelta"] = "p78-rog-pelta.webp",
            ["HyperX Cloud Flight 2"] = "p79-hyperx-cf2.webp",
            ["Razer Barracuda X Chroma"] = "p80-razer-barracuda-x-chroma.webp",
            ["Logitech G522 Lightspeed"] = "p81-logitech-g522.webp",
            ["Corsair VOID MAX V2"] = "p82-corsair-void-max-v2.webp",
            ["Shokz OpenSwim Pro"] = "p83-shokz-openswim-pro.webp",
            ["Shokz OpenFit 2+"] = "p84-shokz-openfit2plus.webp",
            ["Beats Powerbeats Pro 2"] = "p85-powerbeats-pro2.webp",
            ["JBL Endurance Pace"] = "p86-jbl-endurance-pace.webp",
            ["Sennheiser IE 200"] = "p87-sennheiser-ie200.webp",
            ["Moondrop Chu III"] = "p88-moondrop-chu3.webp",
            ["Moondrop Starfield III"] = "p89-moondrop-starfield3.webp",
            ["Truthear Pure"] = "p90-truthear-pure.webp",
            ["7Hz x Crinacle Zero: 3"] = "p91-7hz-zero3.webp",
            ["Kefine Klean SV"] = "p92-kefine-klean-sv.webp",
            ["KZ ZS10 Pro 2"] = "p93-kz-zs10pro2.webp",
            ["Kiwi Ears Orchestra II"] = "p94-kiwi-orchestra2.webp",
            ["ZiiGaat Doscinco"] = "p95-ziigaat-doscinco.webp",
            ["ThieAudio Hype 4 MKII"] = "p96-thieaudio-hype4-mk2.webp",
            ["Topping DX3 Pro+"] = "p97-topping-dx3proplus.webp",
            ["Fiio K11 R2R"] = "p98-fiio-k11-r2r.webp",
            ["iFi ZEN Air DAC 2"] = "p99-ifi-zen-air-dac2.webp",
            ["Moondrop Dawn Pro 2"] = "p100-moondrop-dawn-pro2.webp",
            ["Qudelix-5K"] = "p101-qudelix-5k.webp",
            ["HiBy R4"] = "p102-hiby-r4.webp",
            ["Shanling M0 Pura"] = "p103-shanling-m0-pura.webp",
            ["Fiio Snowsky Disc"] = "p104-fiio-snowsky-disc.webp",
            ["SpinFit CP145 Eartips"] = "p105-spinfit-cp145.webp",
            ["Azla SednaEarfit Origin Eartips"] = "p106-azla-origin.webp",
            ["Đệm Pad Tai Nghe Sony WH-1000XM5"] = "p107-pad-sony-xm5.webp",
            ["Tangzu Tang Sancai Eartips"] = "p108-tangzu-tangsancai.webp",
            ["Sony WH-CH520"] = "p109-sony-wh-ch520.webp",
            ["Beats Solo 4"] = "p110-beats-solo-4.webp",
            ["JBL Live 680NC"] = "p111-jbl-live-680nc.webp",
            ["Marshall Milton A.N.C."] = "p112-marshall-milton-a-n-c.webp",
            ["Sony MDR-ZX110AP"] = "p113-sony-mdr-zx110ap.webp",
            ["JBL Tune 520BT"] = "p114-jbl-tune-520bt.webp",
            ["Tanchjim Kara"] = "p115-tanchjim-kara.webp",
        };

        // Khớp tên chính xác trước; fallback so khớp đã chuẩn hóa dấu câu/khoảng trắng
        // và chỉ nhận khi DUY NHẤT (tránh gán nhầm ảnh giữa các model gần giống tên).
        static string NormalizeName(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        string? ResolveImageFile(string productName)
        {
            if (map.TryGetValue(productName, out var exact)) return exact;
            var normalized = NormalizeName(productName);
            var hits = map.Where(kv => NormalizeName(kv.Key) == normalized).ToList();
            return hits.Count == 1 ? hits[0].Value : null;
        }

        var products = await db.Products.ToListAsync();
        var changed = false;
        foreach (var p in products)
        {
            var file = ResolveImageFile(p.Name);
            if (file is null) continue;
            var abs = Path.Combine(env.WebRootPath, "user-uploads", "products", "real", file);
            if (!File.Exists(abs)) continue;
            var rel = "/user-uploads/products/real/" + file;
            if (p.ImageUrl != rel) { p.ImageUrl = rel; changed = true; }
        }
        if (changed) await db.SaveChangesAsync();

        // Tự động nạp ảnh bộ sưu tập (gallery) khớp tiền tố "{stem}-g*" trong /user-uploads/products/gallery/
        var galleryDir = Path.Combine(env.WebRootPath, "user-uploads", "products", "gallery");
        if (Directory.Exists(galleryDir))
        {
            var galleryFiles = Directory.GetFiles(galleryDir)
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Cast<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (galleryFiles.Count > 0)
            {
                var existingGallery = await db.ProductImages
                    .Select(pi => new { pi.ProductId, pi.ImageUrl })
                    .ToListAsync();
                var gallerySet = existingGallery
                    .Select(x => (x.ProductId, x.ImageUrl))
                    .ToHashSet();
                var galleryChanged = false;
                foreach (var p in products)
                {
                    var file = ResolveImageFile(p.Name);
                    if (file is null) continue;
                    var stem = Path.GetFileNameWithoutExtension(file);
                    var prefix = stem + "-g";
                    var sortOrder = 1;
                    foreach (var gf in galleryFiles.Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        var relGallery = "/user-uploads/products/gallery/" + gf;
                        if (gallerySet.Add((p.Id, relGallery)))
                        {
                            db.ProductImages.Add(new TaiNgheVN.Core.Entities.ProductImage
                            {
                                ProductId = p.Id,
                                ImageUrl = relGallery,
                                SortOrder = sortOrder
                            });
                            galleryChanged = true;
                        }
                        sortOrder++;
                    }
                }
                if (galleryChanged) await db.SaveChangesAsync();
            }
        }
    }

    /// <summary>
    /// Seed thêm categories + sản phẩm (check theo Name/Tên).
    /// Resolve category THEO TÊN (có alias cho DB bị đổi tên, tự tạo nếu thiếu),
    /// KHÔNG fallback Id số. Đồng thời sửa CategoryId cho SP đã gán sai trước đây.
    /// Không cần migration vì insert runtime.
    /// </summary>
    internal static async Task SeedExtendedCatalogAsync(AppDbContext db)
    {
        // Đảm bảo category theo tên (alias = tên khác cùng nghĩa trong DB người dùng)
        async Task<int> EnsureCat(string exact, string[]? aliases, string desc, int sort)
        {
            var cat = await db.Categories.FirstOrDefaultAsync(c => c.Name == exact);
            if (cat is null && aliases is not null)
                foreach (var a in aliases)
                {
                    cat = await db.Categories.FirstOrDefaultAsync(c => c.Name == a);
                    if (cat is not null) break;
                }
            if (cat is null)
            {
                cat = new TaiNgheVN.Core.Entities.Category { Name = exact, Description = desc, SortOrder = sort };
                db.Categories.Add(cat);
                await db.SaveChangesAsync();
            }
            return cat.Id;
        }

        var catByKey = new Dictionary<int, int>
        {
            [1] = await EnsureCat("Over-ear", null, "Tai nghe trùm đầu.", 1),
            [2] = await EnsureCat("In-ear (TWS)", new[] { "True Wireless" }, "Tai nghe true wireless.", 2),
            [3] = await EnsureCat("Gaming", null, "Tai nghe gaming.", 3),
            [4] = await EnsureCat("Sport", null, "Tai nghe thể thao.", 4),
            [5] = await EnsureCat("IEM Có dây", new[] { "In-Ear (Có dây)", "In-ear có dây" }, "Tai nghe in-ear có dây Hi-Fi.", 5),
            [6] = await EnsureCat("DAC & AMP", null, "DAC/AMP để bàn và di động.", 6),
            [7] = await EnsureCat("Máy nghe nhạc", null, "Máy nghe nhạc lossless (DAP).", 7),
            [8] = await EnsureCat("Phụ kiện", null, "Eartip, pad, hộp đựng, dây nâng cấp.", 8),
            [9] = await EnsureCat("On ear", new[] { "On-ear" }, "Tai nghe chụp tai nhỏ gọn (on-ear).", 9),
        };

        foreach (var (p, variants) in TaiNgheVN.Infrastructure.Data.ExtendedCatalogSeed.Catalog)
        {
            var targetCatId = catByKey.TryGetValue(p.CategoryId ?? 5, out var cid) ? cid : catByKey[5];
            var existing = await db.Products.FirstOrDefaultAsync(x => x.Name == p.Name);
            if (existing is not null)
            {
                // Sửa SP từng bị gán nhầm category (vd DAC rơi vào Earbud)
                if (existing.CategoryId != targetCatId)
                {
                    existing.CategoryId = targetCatId;
                    await db.SaveChangesAsync();
                }

                // Nâng cấp dữ liệu seed cũ: variant "fixed" ở đúng giá gốc khiến sale sản phẩm
                // bị bỏ qua trên storefront nhưng vẫn hiện trong Admin filter "sale".
                if (existing.SalePrice.HasValue && existing.SalePrice < existing.Price)
                {
                    var existingVariants = await db.ProductVariants
                        .Where(v => v.ProductId == existing.Id)
                        .ToListAsync();
                    if (TaiNgheVN.Infrastructure.Data.ExtendedCatalogSeed.HasLegacyFixedSaleVariants(existing, existingVariants))
                    {
                        foreach (var existingVariant in existingVariants)
                            existingVariant.PriceType = "base";
                        await db.SaveChangesAsync();
                    }
                }
                continue;
            }
            var entity = new TaiNgheVN.Core.Entities.Product
            {
                Name = p.Name, Brand = p.Brand, Price = p.Price, SalePrice = p.SalePrice, SaleEndDate = p.SaleEndDate,
                Stock = p.Stock, CategoryId = targetCatId,
                Description = p.Description, TechSpecsJson = p.TechSpecsJson,
                ConcurrencyStamp = Guid.NewGuid().ToString(), CreatedDate = DateTime.UtcNow
            };
            db.Products.Add(entity);
            await db.SaveChangesAsync();
            foreach (var seedVariant in variants)
            {
                var safeSku = seedVariant.Sku;
                if (await db.ProductVariants.AnyAsync(v => v.SKU == safeSku))
                    safeSku += "-" + entity.Id;
                db.ProductVariants.Add(
                    TaiNgheVN.Infrastructure.Data.ExtendedCatalogSeed.CreateVariant(entity, seedVariant, safeSku));
            }
            await db.SaveChangesAsync();
            // Sync stock tổng
            entity.Stock = variants.Sum(v => v.Stock);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// If products have no ImageUrl but there are image files in wwwroot/user-uploads/products,
    /// auto-assign them round-robin. This ensures seed products get images even after DB recreation.
    /// </summary>
    static async Task SeedProductImagesAsync(AppDbContext db, IServiceProvider sp)
    {
        var env = sp.GetRequiredService<IWebHostEnvironment>();
        var uploadsDir = Path.Combine(env.WebRootPath, "user-uploads", "products");

        if (!Directory.Exists(uploadsDir)) return;

        var imageFiles = Directory.GetFiles(uploadsDir, "*.*")
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                      || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                      || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                      || f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            .Select(f => "/user-uploads/products/" + Path.GetFileName(f))
            .OrderBy(f => f)
            .ToList();

        if (imageFiles.Count == 0) return;

        var productsWithoutImage = await db.Products
            .Where(p => p.ImageUrl == null || p.ImageUrl == "")
            .OrderBy(p => p.Id)
            .ToListAsync();

        if (productsWithoutImage.Count == 0) return;

        for (int i = 0; i < productsWithoutImage.Count; i++)
        {
            // Round-robin assign images to products
            productsWithoutImage[i].ImageUrl = imageFiles[i % imageFiles.Count];
        }

        await db.SaveChangesAsync();
    }
}
