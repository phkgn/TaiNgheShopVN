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

app.UseHttpsRedirection();
app.UseStaticFiles();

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

    // ──── Auto-assign uploaded images to products without ImageUrl ────
    await SeedProductImagesAsync(db, serviceProvider);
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
