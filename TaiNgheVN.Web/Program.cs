using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;

var builder = WebApplication.CreateBuilder(args);

// ----- Database -----
var provider = builder.Configuration.GetValue<string>("DatabaseProvider") ?? "Sqlite";
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

if (provider == "SqlServer")
{
    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseSqlServer(connectionString, o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
}
else
{
    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseSqlite(connectionString, o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
}

// ----- ASP.NET Core Identity -----
builder.Services.AddIdentity<AppUser, IdentityRole>(options =>
{
    // Password policy
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequiredLength = 6;

    // User settings
    options.User.RequireUniqueEmail = true;

    // Lockout settings
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;

    // Prevent redirect for SignalR/API requests — return proper status codes
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/hubs") ||
            context.Request.Headers.XRequestedWith == "XMLHttpRequest")
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/hubs") ||
            context.Request.Headers.XRequestedWith == "XMLHttpRequest")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
        else
        {
            context.Response.Redirect(context.RedirectUri);
        }
        return Task.CompletedTask;
    };
});

// ----- Dependency Injection -----
builder.Services.AddScoped<IProductRepository, ProductRepository>();
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddScoped<IFileStorageService, LocalFileStorageService>();

// ----- Payment Gateway -----
builder.Services.AddScoped<IPaymentGateway, MockPaymentService>();

// ----- Email Sender (local file for dev) -----
builder.Services.AddScoped<TaiNgheVN.Core.Interfaces.IEmailSender, TaiNgheVN.Infrastructure.Services.LocalFileEmailSender>();

// ----- Perf: compression + caching -----
builder.Services.AddResponseCompression(o => { o.EnableForHttps = true; });
builder.Services.AddResponseCaching();
builder.Services.AddMemoryCache();

// ----- Session (for shopping cart) -----
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
});

// ----- Cart Service -----
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICartService, TaiNgheVN.Web.Services.DbCartService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.DbCartService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.StockService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.AuditLogger>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.ReportExporter>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<TaiNgheVN.Web.Services.SemanticSuggestService>();
builder.Services.AddSingleton<TaiNgheVN.Web.Services.JwtService>();

// ----- JWT Bearer cho Mobile API (không đụng cookie MVC) -----
// Deploy: đặt env Jwt__Key (≥32 ký tự). Dev thiếu key → dùng key dev-only.
var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrEmpty(jwtKey) && builder.Environment.IsDevelopment())
{
    jwtKey = "DEV-ONLY-TaiNgheVN-local-jwt-key-32chars!!";
    builder.Configuration["Jwt:Key"] = jwtKey;
}
if (!string.IsNullOrEmpty(jwtKey) && jwtKey.Length >= 32)
{
    builder.Services.AddAuthentication()
        .AddJwtBearer("Bearer", options =>
        {
            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtKey)),
                ValidateIssuer = true,
                ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "TaiNgheVN",
                ValidateAudience = true,
                ValidAudience = builder.Configuration["Jwt:Audience"] ?? "TaiNgheVN-Mobile",
                ClockSkew = TimeSpan.FromMinutes(2)
            };
        });
}
else
{
    Console.WriteLine("[WARN] Jwt:Key thiếu/ngắn — /api/auth/token trả 503. Đặt env Jwt__Key khi deploy.");
}

// ----- Swagger (chỉ Development) -----
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "TaiNgheVN API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Dán JWT: Bearer {token}"
    });
    options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        { new Microsoft.OpenApi.Models.OpenApiSecurityScheme { Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" } }, Array.Empty<string>() }
    });
});

// Add services to the container.
builder.Services.AddControllersWithViews();
builder.Services.AddSignalR();

var app = builder.Build();

// ----- Auto-migrate & seed on startup (always, to preserve data across restarts) -----
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();          // Chỉ áp dụng migration mới, KHÔNG xóa dữ liệu cũ

    // Seed roles and users (idempotent – chỉ tạo nếu chưa có)
    await SeedDataAsync(scope.ServiceProvider);
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
else
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
// Block public access to dev email dumps
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/sent-emails", StringComparison.OrdinalIgnoreCase))
    {
        ctx.Response.StatusCode = 404;
        await ctx.Response.WriteAsync("Not found");
        return;
    }
    await next();
});
app.UseResponseCompression();
app.UseResponseCaching();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.File.PhysicalPath ?? "";
        // user-uploads thay đổi thường xuyên -> không cache lâu
        if (path.Contains("user-uploads", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=3600";
        }
        else
        {
            // lib/css/js có version -> cache 1 năm
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        }
    }
});

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();
app.UseSession();

app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Dashboard}/{action=Index}/{id?}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Products}/{action=Index}/{id?}");

app.MapHub<TaiNgheVN.Web.Hubs.AdminHub>("/hubs/admin");
app.MapHub<TaiNgheVN.Web.Hubs.ChatHub>("/hubs/chat");

app.Run();

// ===== Seed Data Method =====
static async Task SeedDataAsync(IServiceProvider serviceProvider)
{
    var roleManager = serviceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    var userManager = serviceProvider.GetRequiredService<UserManager<AppUser>>();
    var db = serviceProvider.GetRequiredService<AppDbContext>();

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

    // Seed Admin
    const string adminEmail = "admin@tainghe.vn";
    if (await userManager.FindByEmailAsync(adminEmail) is null)
    {
        var admin = new AppUser
        {
            UserName = adminEmail,
            Email = adminEmail,
            FullName = "Quản Trị Viên",
            Address = "123 Nguyễn Huệ, Q.1, TP.HCM",
            MembershipPoints = 10000,
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(admin, "Admin@123");
        if (result.Succeeded)
        {
            await userManager.AddToRoleAsync(admin, "Admin");
        }
    }

    // Seed regular Customer with Silver membership
    const string userEmail = "khach@tainghe.vn";
    if (await userManager.FindByEmailAsync(userEmail) is null)
    {
        var user = new AppUser
        {
            UserName = userEmail,
            Email = userEmail,
            FullName = "Nguyễn Văn Khách",
            Address = "45 Lê Lợi, Q.3, TP.HCM",
            MembershipPoints = 2000,
            EmailConfirmed = true
        };
        var result = await userManager.CreateAsync(user, "User@123");
        if (result.Succeeded)
        {
            await userManager.AddToRoleAsync(user, "Customer");
        }
    }

    // ──── Mở rộng catalog ~30 sản phẩm (idempotent) ────
    await SeedExtendedCatalogAsync(db);

    // ──── Migrate AppUser.Address cũ → UserAddresses mặc định (idempotent) ────
    var usersWithAddr = await db.Users.ToListAsync();
    bool addrChanged = false;
    foreach (var u in usersWithAddr)
    {
        if (string.IsNullOrWhiteSpace(u.Address)) continue;
        bool hasAddr = await db.UserAddresses.AnyAsync(a => a.UserId == u.Id);
        if (hasAddr) continue;
        db.UserAddresses.Add(new TaiNgheVN.Core.Entities.UserAddress
        {
            UserId = u.Id, ReceiverName = u.FullName, Phone = u.PhoneNumber ?? "",
            Detail = u.Address, IsDefault = true
        });
        addrChanged = true;
    }
    if (addrChanged) await db.SaveChangesAsync();

    // ──── Gán ảnh thật đã tải về (idempotent, ghi đè ảnh placeholder) ────
    await SeedRealProductImagesAsync(db, serviceProvider);

    // ──── Auto-assign uploaded images to products without ImageUrl ────
    await SeedProductImagesAsync(db, serviceProvider);

    // ──── Log mẫu cho từng tác vụ admin (idempotent) ────
    await SeedSampleAdminLogsAsync(db);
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
        => await db.Products.FirstOrDefaultAsync(p => p.Name == name);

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
        po.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = k11.Id, Quantity = 10, CostPrice = 2_400_000 });
        po.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = spinfit.Id, Quantity = 50, CostPrice = 180_000 });
        db.PurchaseOrders.Add(po);
        await db.SaveChangesAsync();
        db.StockLogs.Add(new TaiNgheVN.Core.Entities.StockLog
        {
            ProductId = k11.Id, ChangeQty = 10, OldStock = k11.Stock, NewStock = k11.Stock + 10,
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
            draft.Items.Add(new TaiNgheVN.Core.Entities.PurchaseOrderItem { ProductId = chu2.Id, Quantity = 40, CostPrice = 380_000 });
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
static async Task SeedRealProductImagesAsync(AppDbContext db, IServiceProvider sp)
{
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Sony WH-1000XM5"] = "p01-sony-xm5.webp",
        ["Apple AirPods Pro 2"] = "p02-airpods-pro2.jpg",
        ["Samsung Galaxy Buds2 Pro"] = "p03-buds2pro.png",
        ["SteelSeries Arctis Nova Pro"] = "p04-steelseries-nova.jpg",
        ["JBL Endurance Peak 3"] = "p05-jbl-peak3.png",
        ["Bose QuietComfort Ultra"] = "p06-bose-qcultra.png",
        ["Sony WH-1000XM6"] = "p08-sony-xm6.webp",
        ["Sennheiser Momentum 4 Wireless"] = "p09-sennheiser-m4.jpg",
        ["Bose QuietComfort Ultra Gen 2"] = "p10-bose-qcgen2.avif",
        ["Marshall Monitor III ANC"] = "p11-marshall-m3.jpg",
        ["JBL Live 770NC"] = "p12-jbl-770nc.jpg",
        ["Audio-Technica ATH-M50xBT2"] = "p13-ath-m50xbt2.jpg",
        ["Sony ULT Wear"] = "p14-sony-ult.webp",
        ["Apple AirPods Max USB-C"] = "p15-airpods-max.png",
        ["Sony WF-1000XM5"] = "p16-sony-wf5.webp",
        ["Technics EAH-AZ100"] = "p17-technics-az100.jpg",
        ["Bose QuietComfort Earbuds II"] = "p18-bose-qcbuds.png",
        ["Samsung Galaxy Buds3 Pro"] = "p19-buds3pro.png",
        ["Soundcore Liberty 4 Pro"] = "p20-soundcore-l4p.png",
        ["EarFun Air Pro 4"] = "p21-earfun-ap4.jpg",
        ["JBL Live Beam 3"] = "p22-jbl-beam3.jpg",
        ["Nothing Ear (a)"] = "p23-nothing-eara.png",
        ["Moondrop Aria 2"] = "p24-moondrop-aria2.jpg",
        ["Moondrop Chu 2"] = "p25-moondrop-chu2.jpg",
        ["Truthear Hexa"] = "p26-truthear-hexa.jpg",
        ["Simgot EW200"] = "p27-simgot-ew200.jpg",
        ["7Hz Sonus"] = "p28-7hz-sonus.jpg",
        ["Fiio FH3"] = "p29-fiio-fh3.jpg",
        ["Tangzu Wan'er S.G"] = "p30-tangzu-waner.jpg",
        ["KZ ZAX"] = "p31-kz-zax.jpg",
        ["HyperX Cloud III"] = "p32-hyperx-c3.jpg",
        ["Logitech G Pro X 2 Lightspeed"] = "p33-logitech-gpx2.png",
        ["Razer BlackShark V2 Pro 2024"] = "p34-razer-bsv2.jpg",
        ["Corsair Virtuoso RGB XT"] = "p35-corsair-virtuoso.webp",
        ["Shokz OpenRun Pro 2"] = "p36-shokz-orpro2.png",
        ["JBL Reflect Aero"] = "p37-jbl-aero.webp",
        ["Fiio K11 DAC/AMP Để Bàn"] = "p39-fiio-k11.svg",
        ["Fiio KA11 Dongle DAC"] = "p40-fiio-ka11.svg",
        ["Moondrop Dawn Pro"] = "p41-moondrop-dawnpro.svg",
        ["Shanling UA2 Plus"] = "p42-shanling-ua2p.svg",
        ["Fiio BTR15 Bluetooth DAC/AMP"] = "p43-fiio-btr15.svg",
        ["iFi Zen DAC V3"] = "p44-ifi-zenv3.svg",
        ["HiBy R3 II"] = "p45-hiby-r3ii.svg",
        ["Shanling M1s"] = "p46-shanling-m1s.svg",
        ["Sony NW-A306 Walkman"] = "p47-sony-a306.svg",
        ["Fiio M11s"] = "p48-fiio-m11s.svg",
        ["SpinFit CP100 Eartips"] = "p49-spinfit-cp100.svg",
        ["Final Audio Type E Eartips"] = "p50-final-typee.svg",
        ["Comply Foam Tips T-500"] = "p51-comply-t500.svg",
        ["Dekoni Elite Velour Pads"] = "p52-dekoni-velour.svg",
        ["Brainwavz HM5 Pleather Pads"] = "p53-brainwavz-hm5.svg",
        ["Hộp Đựng Tai Nghe Chống Sốc"] = "p54-tnv-case.svg",
        ["Dây IEM Tripowin Zonie 0.78mm"] = "p55-tripowin-zonie.svg",
        ["Fiio UTWS5 APTX Module Bluetooth"] = "p56-fiio-utws5.svg",
        ["Bộ Vệ Sinh Tai Nghe 5 Món"] = "p57-tnv-clean.svg",
        ["Giá Treo Tai Nghe New Bee"] = "p58-newbee-stand.svg",
    };

    var products = await db.Products.ToListAsync();
    var changed = false;
    foreach (var p in products)
    {
        if (!map.TryGetValue(p.Name, out var file))
        {
            // Fallback: khớp gần đúng 10 ký tự đầu (phòng dấu nháy đơn/kép khác nhau)
            var hit = map.FirstOrDefault(kv => p.Name.StartsWith(kv.Key[..Math.Min(10, kv.Key.Length)], StringComparison.OrdinalIgnoreCase));
            if (hit.Key is null) continue;
            file = hit.Value;
        }
        var abs = Path.Combine(env.WebRootPath, "user-uploads", "products", "real", file);
        if (!File.Exists(abs)) continue;
        var rel = "/user-uploads/products/real/" + file;
        if (p.ImageUrl != rel) { p.ImageUrl = rel; changed = true; }
    }
    if (changed) await db.SaveChangesAsync();
}

/// <summary>
/// Seed thêm categories + sản phẩm (check theo Name/Tên).
/// Resolve category THEO TÊN (có alias cho DB bị đổi tên, tự tạo nếu thiếu),
/// KHÔNG fallback Id số. Đồng thời sửa CategoryId cho SP đã gán sai trước đây.
/// Không cần migration vì insert runtime.
/// </summary>
static async Task SeedExtendedCatalogAsync(AppDbContext db)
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
        foreach (var (color, option, price, stock, sku) in variants)
        {
            var safeSku = sku;
            if (await db.ProductVariants.AnyAsync(v => v.SKU == safeSku))
                safeSku += "-" + entity.Id;
            db.ProductVariants.Add(new TaiNgheVN.Core.Entities.ProductVariant
            {
                ProductId = entity.Id, Color = color, OptionName = option, PriceType = "fixed",
                Price = price ?? entity.Price, ExtraPrice = 0, Stock = stock, SKU = safeSku
            });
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



