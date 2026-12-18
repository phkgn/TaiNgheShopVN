using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Interfaces;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Web.Services;

// ISSUE-DB-010: resolve the app root deterministically from the Web assembly location instead of
// the process current working directory. Running the same build from any CWD (repo root, project
// folder, scripts) now loads the same appsettings/static files and the same canonical SQLite file.
var webAssemblyDirectory = Path.GetDirectoryName(typeof(DatabaseConnectionResolver).Assembly.Location);
var appBaseDirectory = string.IsNullOrWhiteSpace(webAssemblyDirectory)
    ? AppContext.BaseDirectory
    : webAssemblyDirectory;
var explicitContentRoot = Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT");
if (string.IsNullOrWhiteSpace(explicitContentRoot))
{
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i].StartsWith("--contentRoot=", StringComparison.OrdinalIgnoreCase))
        {
            explicitContentRoot = args[i]["--contentRoot=".Length..];
            break;
        }
        if (string.Equals(args[i], "--contentRoot", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            explicitContentRoot = args[i + 1];
            break;
        }
    }
}
var deterministicContentRoot = string.IsNullOrWhiteSpace(explicitContentRoot)
    ? DatabaseConnectionResolver.ResolveApplicationRoot(appBaseDirectory)
    : Path.GetFullPath(explicitContentRoot);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = deterministicContentRoot
});

// Ẩn header "Server: Kestrel" để không lộ phiên bản web server
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.AddJsonConsole();
}

// ----- Database (EF Migrations hiện tại build cho SQLite; chặn cấu hình provider không tương thích sớm) -----
var provider = builder.Configuration.GetValue<string>("DatabaseProvider") ?? "Sqlite";
var connectionString = DatabaseConnectionResolver.ResolveSqliteConnectionString(
    builder.Configuration.GetConnectionString("DefaultConnection"),
    appBaseDirectory);

if (!string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
{
    throw new NotSupportedException(
        $"DatabaseProvider='{provider}' chưa được hỗ trợ bởi bộ EF Migrations hiện tại (chỉ hỗ trợ Sqlite). Hãy tạo migrations riêng cho provider đích trước khi chuyển.");
}

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(connectionString, o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));

// ----- DataProtection Keys (persist ra volume trong Docker để restart không làm văng session/antiforgery) -----
var dpKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dpKeysPath))
{
    Directory.CreateDirectory(dpKeysPath);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath))
        .SetApplicationName("TaiNgheVN");
}

// ----- Reverse Proxy Forwarded Headers (opt-in; Nginx / Cloudflare / ALB) -----
// Mặc định tắt (an toàn cho Kestrel trực tiếp/docker-compose): X-Forwarded-For bị bỏ qua.
// Khi bật phải khai báo KnownProxies/KnownNetworks tin cậy; thiếu/sai sẽ fail-fast (fail-closed).
var forwardedHeadersEnabled = TaiNgheVN.Web.Services.ClientIpSecurity.ConfigureForwardedHeaders(
    builder.Services, builder.Configuration);

// ----- Health Checks -----
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database");

// ----- Rate Limiting (chống brute-force login, spam đăng ký, spam checkout) -----
// Partition key dùng client IP đã resolve qua ForwardedHeaders (chỉ tin proxy được cấu hình), không đọc raw XFF.
builder.Services.AddRateLimiter(options =>
    TaiNgheVN.Web.Services.ClientIpSecurity.ConfigureRateLimiter(options, builder.Configuration));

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
    options.SignIn.RequireConfirmedEmail = builder.Configuration.GetValue("Identity:RequireConfirmedEmail", false);

    // Lockout settings
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

// Kiểm tra SecurityStamp mỗi 30 giây (thay vì mặc định 30 phút) để thu hồi session nhanh khi bị khóa hoặc hạ quyền
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromSeconds(30);
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;

    // Prevent redirect for SignalR/API/AJAX(JSON) requests — return proper status codes
    static bool WantsJsonOrAjax(HttpRequest req) =>
        req.Path.StartsWithSegments("/hubs")
        || req.Headers.XRequestedWith == "XMLHttpRequest"
        || (req.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase));

    options.Events.OnRedirectToLogin = context =>
    {
        if (WantsJsonOrAjax(context.Request))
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
        if (WantsJsonOrAjax(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
        else
        {
            // Stealth 404: không redirect sang /Account/AccessDenied để không lộ tài nguyên tồn tại
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        return Task.CompletedTask;
    };
});

// ----- Dependency Injection -----
builder.Services.AddScoped<IProductRepository, ProductRepository>();
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddScoped<IFileStorageService, LocalFileStorageService>();

// ----- Store Info -----
builder.Services.Configure<TaiNgheVN.Core.Models.StoreOptions>(builder.Configuration.GetSection(TaiNgheVN.Core.Models.StoreOptions.SectionName));

// ----- Payment lifecycle (ISSUE-PAYMENT-007: TTL đơn online Pending + chu kỳ dọn đơn hết hạn) -----
builder.Services.Configure<TaiNgheVN.Core.Models.PaymentOptions>(builder.Configuration.GetSection(TaiNgheVN.Core.Models.PaymentOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);

// ----- Payment Gateway -----
builder.Services.AddScoped<IPaymentGateway, MockPaymentService>();
builder.Services.Configure<TaiNgheVN.Core.Models.VietQrOptions>(builder.Configuration.GetSection(TaiNgheVN.Core.Models.VietQrOptions.SectionName));
builder.Services.Configure<MoMoOptions>(builder.Configuration.GetSection(MoMoOptions.SectionName));
builder.Services.AddHttpClient<IMoMoPaymentService, MoMoPaymentService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});

// ----- Email Sender (SMTP thật; LocalFileEmailSender chỉ là fallback Development/Testing) -----
// Production/Staging thiếu Email:Smtp fail-fast ngay khi khởi động — không ghi token/PII ra wwwroot/sent-emails.
var smtpEmailOptions = new TaiNgheVN.Infrastructure.Services.SmtpEmailOptions();
builder.Configuration.GetSection(TaiNgheVN.Infrastructure.Services.SmtpEmailOptions.SectionName).Bind(smtpEmailOptions);
if (!TaiNgheVN.Infrastructure.Services.LocalFileEmailSender.IsFileFallbackAllowed(builder.Environment)
    && !smtpEmailOptions.IsConfigured)
{
    throw new InvalidOperationException(
        $"Email:Smtp chưa được cấu hình cho môi trường {builder.Environment.EnvironmentName}. " +
        "Bắt buộc đặt Email__Smtp__Username và Email__Smtp__Password (và tùy chọn Host/Port/FromEmail) qua biến môi trường hoặc user-secrets — " +
        "không cho phép fallback ghi file email/token.");
}
builder.Services.Configure<TaiNgheVN.Infrastructure.Services.SmtpEmailOptions>(
    builder.Configuration.GetSection(TaiNgheVN.Infrastructure.Services.SmtpEmailOptions.SectionName));
builder.Services.AddScoped<TaiNgheVN.Infrastructure.Services.LocalFileEmailSender>();
builder.Services.AddScoped<TaiNgheVN.Core.Interfaces.IEmailSender, TaiNgheVN.Infrastructure.Services.SmtpEmailSender>();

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
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
});

// ----- Cart Service -----
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICartService, TaiNgheVN.Web.Services.DbCartService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.DbCartService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.StockService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.AuditLogger>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.PendingOrderExpiryService>();
builder.Services.AddHostedService<TaiNgheVN.Web.Services.PendingOrderExpiryHostedService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.ReportExporter>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<TaiNgheVN.Web.Services.SemanticSuggestService>();
builder.Services.AddSingleton<TaiNgheVN.Web.Services.JwtService>();
builder.Services.AddSingleton<TaiNgheVN.Web.Services.VnLocationsService>();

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
                ValidAlgorithms = new[] { Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256 },
                ValidateIssuer = true,
                ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "TaiNgheVN",
                ValidateAudience = true,
                ValidAudience = builder.Configuration["Jwt:Audience"] ?? "TaiNgheVN-Mobile",
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(2)
            };
            // ISSUE-AUTH-004: revoke issued tokens on logout / lock / role / password / 2FA changes.
            options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
            {
                OnTokenValidated = TaiNgheVN.Web.Services.JwtTokenRevocation.ValidateAsync
            };
        });
}
else
{
    // ISSUE-AUTH-007: vẫn đăng ký scheme "Bearer" (fail-closed) để [Authorize(AuthenticationSchemes="Bearer")]
    // trả 503 JSON nhất quán với /api/auth/token thay vì ném 500 "No authentication handler for scheme 'Bearer'".
    builder.Services.AddAuthentication()
        .AddScheme<AuthenticationSchemeOptions, TaiNgheVN.Web.Services.DisabledJwtBearerAuthenticationHandler>(
            TaiNgheVN.Web.Services.DisabledJwtBearerAuthenticationHandler.SchemeName, _ => { });
    Console.WriteLine("[WARN] Jwt:Key thiếu/ngắn — /api/auth/token và /api/orders trả 503. Đặt env Jwt__Key khi deploy.");
}

// ----- External OAuth (Google & Facebook) — chỉ bật khi có đủ credentials, thiếu thì nút tự ẩn -----
var googleClientId = builder.Configuration["Authentication:Google:ClientId"];
var googleClientSecret = builder.Configuration["Authentication:Google:ClientSecret"];
if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    builder.Services.AddAuthentication().AddGoogle(options =>
    {
        options.ClientId = googleClientId.Trim();
        options.ClientSecret = googleClientSecret.Trim();
        options.AccessDeniedPath = "/Account/Login";
        // Map claim xác thực email của Google vào principal để callback chỉ tin email đã verified.
        options.Events.OnCreatingTicket = ctx =>
        {
            if (ctx.User.ValueKind == System.Text.Json.JsonValueKind.Object &&
                ctx.User.TryGetProperty("email_verified", out var verified))
            {
                var isVerified = verified.ValueKind == System.Text.Json.JsonValueKind.True ||
                    (verified.ValueKind == System.Text.Json.JsonValueKind.String &&
                     string.Equals(verified.GetString(), "true", StringComparison.OrdinalIgnoreCase));
                ctx.Identity?.AddClaim(new System.Security.Claims.Claim(
                    "email_verified", isVerified ? "true" : "false"));
            }
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = ctx =>
        {
            ctx.Response.Redirect("/Account/Login?remoteError=google_cancelled");
            ctx.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

var fbAppId = builder.Configuration["Authentication:Facebook:AppId"];
var fbAppSecret = builder.Configuration["Authentication:Facebook:AppSecret"];
if (!string.IsNullOrWhiteSpace(fbAppId) && !string.IsNullOrWhiteSpace(fbAppSecret))
{
    builder.Services.AddAuthentication().AddFacebook(options =>
    {
        options.AppId = fbAppId.Trim();
        options.AppSecret = fbAppSecret.Trim();
        options.AccessDeniedPath = "/Account/Login";
        options.Events.OnRemoteFailure = ctx =>
        {
            ctx.Response.Redirect("/Account/Login?remoteError=facebook_cancelled");
            ctx.HandleResponse();
            return Task.CompletedTask;
        };
    });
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
    var sqliteDataSource = db.Database.GetDbConnection().DataSource;
    Console.WriteLine($"[Database] SQLite Data Source: {sqliteDataSource}");
    db.Database.Migrate();          // Chỉ áp dụng migration mới, KHÔNG xóa dữ liệu cũ
    if (db.Database.IsSqlite())
    {
        // WAL + busy_timeout giảm lỗi SQLITE_BUSY khi nhiều request ghi đồng thời
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;");
    }

    // Seed roles and users (idempotent – chỉ tạo nếu chưa có)
    await SeedDataAsync(scope.ServiceProvider);
}

// Global Exception Handler: chặn tuyệt đối rò rỉ stack trace / đường dẫn nội bộ ở MỌI môi trường (kể cả Development).
// Lỗi chi tiết chỉ ghi ra server log (ILogger); client chỉ nhận trang /Home/Error hoặc JSON 500 sạch.
app.UseWhen(
    ctx => TaiNgheVN.Web.Services.SecurityGuards.IsJsonOrAjaxRequest(ctx.Request),
    branch => branch.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
            if (feature?.Error is not null)
            {
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GlobalExceptionHandler");
                logger.LogError(feature.Error, "Unhandled API exception at {Path} (TraceId: {TraceId})", feature.Path, context.TraceIdentifier);
            }

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                message = "Đã xảy ra lỗi hệ thống. Vui lòng thử lại sau.",
                traceId = context.TraceIdentifier
            });
        });
    }));

app.UseWhen(
    ctx => !TaiNgheVN.Web.Services.SecurityGuards.IsJsonOrAjaxRequest(ctx.Request),
    branch => branch.UseExceptionHandler("/Home/Error"));

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}
else
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (forwardedHeadersEnabled)
{
    app.UseForwardedHeaders();
}
app.UseHttpsRedirection();
// Block public access to dev email dumps.
// Chuẩn hóa path (giải mã %xx, đổi '\' → '/', gộp '//', bỏ dấu '.'/' ' cuối segment
// — Windows coi "sent-emails." là "sent-emails") để chặn cả //sent-emails/... và /sent-emails./...
app.Use(async (ctx, next) =>
{
    var raw = Uri.UnescapeDataString(ctx.Request.Path.Value ?? string.Empty).Replace('\\', '/');
    foreach (var seg in raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
    {
        var normalized = seg.Trim().TrimEnd('.', ' ');
        if (string.Equals(normalized, "sent-emails", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 404;
            ctx.Response.ContentType = "text/plain";
            await ctx.Response.WriteAsync("Not found");
            return;
        }
    }
    await next();
});
app.UseResponseCompression();
app.UseResponseCaching();

// Format every number, price and date in Vietnamese (8.490.000₫, 35,2%) consistently.
var vietnamese = new CultureInfo("vi-VN");
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture(vietnamese),
    SupportedCultures = new[] { vietnamese },
    SupportedUICultures = new[] { vietnamese }
});

// Baseline security headers. CSP uses a per-request nonce (see CspPolicy/CspNonce) instead of
// 'unsafe-inline': inline scripts/styles rendered by Razor carry the nonce, third-party scripts
// are self-hosted, and form-action keeps MoMo gateway + OAuth origins for POST -> 302 redirects.
var formActionOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "'self'",
    "https://test-payment.momo.vn",
    "https://payment.momo.vn",
    "https://accounts.google.com",
    "https://www.facebook.com",
    "https://m.facebook.com",
    "https://web.facebook.com"
};
var momoEndpointCfg = builder.Configuration["MoMo:Endpoint"];
if (Uri.TryCreate(momoEndpointCfg, UriKind.Absolute, out var momoUri)
    && (momoUri.Scheme == Uri.UriSchemeHttps || momoUri.Scheme == Uri.UriSchemeHttp))
{
    formActionOrigins.Add(momoUri.GetLeftPart(UriPartial.Authority));
}
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    headers[CspPolicy.HeaderName] = CspPolicy.BuildHeader(context.GetCspNonce(), formActionOrigins);
    await next();
});

var staticFileTypes = new FileExtensionContentTypeProvider();
staticFileTypes.Mappings[".avif"] = "image/avif";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticFileTypes,
    OnPrepareResponse = ctx =>
    {
        var reqPath = ctx.Context.Request.Path.Value ?? string.Empty;
        var fileName = Path.GetFileName(reqPath);
        if (string.Equals(fileName, "sw.js", StringComparison.OrdinalIgnoreCase))
        {
            // Service worker tuyệt đối không cache immutable 1 năm (tránh kẹt bản cũ ở trình duyệt)
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        }
        else if (string.Equals(fileName, "robots.txt", StringComparison.OrdinalIgnoreCase)
              || string.Equals(fileName, "manifest.webmanifest", StringComparison.OrdinalIgnoreCase)
              || reqPath.Contains("/user-uploads/", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=3600";
        }
        else if (ctx.Context.Request.Query.ContainsKey("v")
              || reqPath.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase))
        {
            // Chỉ cache 1 năm immutable với file có hash version (?v=) hoặc thư viện vendor cố định
            ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        }
        else
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=86400";
        }
    }
});

// Không re-execute trang HTML lỗi cho request JSON/AJAX (trả body rỗng + status thật
// để FE tự xử lý thay vì nhận HTML rồi res.json() ném lỗi).
app.UseWhen(
    ctx => !ctx.Request.Path.StartsWithSegments("/api")
        && !ctx.Request.Path.StartsWithSegments("/hubs")
        && ctx.Request.Headers.XRequestedWith != "XMLHttpRequest"
        && !ctx.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseStatusCodePagesWithReExecute("/Home/Error", "?code={0}"));

app.UseRouting();
app.UseRateLimiter();

app.UseAuthentication();

// Stealth Admin (Anti-Route-Enumeration): khách vãng lai hoặc user không đủ quyền vào /Admin/*
// sẽ nhận 404 Not Found (y hệt URL không tồn tại), không lộ 302 Login hay 403 AccessDenied.
app.Use(async (context, next) =>
{
    if (TaiNgheVN.Web.Services.SecurityGuards.ShouldStealthHideAs404(context.Request.Path, context.User))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        if (TaiNgheVN.Web.Services.SecurityGuards.IsJsonOrAjaxRequest(context.Request))
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsync("""{"success":false,"message":"Not found"}""");
        }
        return;
    }
    await next();
});

app.UseAuthorization();
app.UseSession();

app.MapHealthChecks("/health");

app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Dashboard}/{action=Index}/{id?}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.MapHub<TaiNgheVN.Web.Hubs.AdminHub>("/hubs/admin");
app.MapHub<TaiNgheVN.Web.Hubs.ChatHub>("/hubs/chat");

app.Run();

// ===== Seed Data Method =====
static async Task SeedDataAsync(IServiceProvider serviceProvider)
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

    // ──── Mở rộng catalog + gán ảnh seed: chỉ chạy ở Development hoặc khi bật Seed:EnableCatalogSeed=true ────
    // Tránh ghi đè ảnh/danh mục sản phẩm thật mỗi lần restart Production.
    if (env.IsDevelopment() || config.GetValue("Seed:EnableCatalogSeed", false))
    {
        await SeedExtendedCatalogAsync(db);
    }

    // ──── Migrate AppUser.Address cũ → UserAddresses mặc định (idempotent) ────
    var usersWithAddr = await db.Users.ToListAsync();
    bool addrChanged = false;
    foreach (var u in usersWithAddr)
    {
        if (string.IsNullOrWhiteSpace(u.Address)) continue;
        bool hasAddr = await db.UserAddresses.AnyAsync(a => a.UserId == u.Id);
        if (hasAddr) continue;
        // ISSUE-CART-006: không migrate địa chỉ cũ có SĐT không hợp lệ theo rule VnPhone.
        if (!TaiNgheVN.Core.Validation.VnPhone.IsValid(u.PhoneNumber)) continue;
        db.UserAddresses.Add(new TaiNgheVN.Core.Entities.UserAddress
        {
            UserId = u.Id, ReceiverName = u.FullName, Phone = u.PhoneNumber!.Trim(),
            Detail = u.Address, IsDefault = true
        });
        addrChanged = true;
    }
    if (addrChanged) await db.SaveChangesAsync();

    if (env.IsDevelopment() || config.GetValue("Seed:EnableCatalogSeed", false))
    {
        await SeedRealProductImagesAsync(db, serviceProvider);
        await SeedProductImagesAsync(db, serviceProvider);
    }

    // ──── Log mẫu & dữ liệu demo dày: TUYỆT ĐỐI chỉ chạy ở Development ────
    if (env.IsDevelopment())
    {
        await SeedSampleAdminLogsAsync(db);
        await TaiNgheVN.Web.Data.DemoDataSeeder.SeedAsync(serviceProvider);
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
        ["Truthear Hexa"] = "p26-truthear-hexa.webp",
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
        ["JBL Reflect Aero"] = "p37-jbl-aero.jpg",
        ["Fiio K11 DAC/AMP Để Bàn"] = "p39-fiio-k11.png",
        ["Fiio KA11 Dongle DAC"] = "p40-fiio-ka11.jpg",
        ["Moondrop Dawn Pro"] = "p41-moondrop-dawnpro.png",
        ["Shanling UA2 Plus"] = "p42-shanling-ua2p.png",
        ["Fiio BTR15 Bluetooth DAC/AMP"] = "p43-fiio-btr15.png",
        ["iFi Zen DAC V3"] = "p44-ifi-zenv3.png",
        ["HiBy R3 II"] = "p45-hiby-r3ii.png",
        ["Shanling M1s"] = "p46-shanling-m1s.png",
        ["Sony NW-A306 Walkman"] = "p47-sony-a306.png",
        ["Fiio M11s"] = "p48-fiio-m11s.jpg",
        ["SpinFit CP100 Eartips"] = "p49-spinfit-cp100.png",
        ["Final Audio Type E Eartips"] = "p50-final-typee.png",
        ["Comply Foam Tips T-500"] = "p51-comply-t500.png",
        ["Dekoni Elite Velour Pads"] = "p52-dekoni-velour.png",
        ["Brainwavz HM5 Pleather Pads"] = "p53-brainwavz-hm5.png",
        ["Hộp Đựng Tai Nghe Chống Sốc"] = "p54-tnv-case.png",
        ["Dây IEM Tripowin Zonie 0.78mm"] = "p55-tripowin-zonie.png",
        ["Fiio UTWS5 APTX Module Bluetooth"] = "p56-fiio-utws5.jpg",
        ["Bộ Vệ Sinh Tai Nghe 5 Món"] = "p57-tnv-clean.png",
        ["Giá Treo Tai Nghe New Bee"] = "p58-newbee-stand.png",
        ["Sennheiser Momentum 5 Wireless"] = "p59-sennheiser-momentum5.webp",
        ["Sennheiser Accentum Wireless"] = "p60-sennheiser-accentum.jpg",
        ["Sennheiser HDB 630"] = "p61-sennheiser-hdb630.jpg",
        ["JBL Live 780NC"] = "p62-jbl-live780nc.jpg",
        ["Marshall Major V"] = "p63-marshall-major5.jpg",
        ["Soundcore Space 2"] = "p64-soundcore-space2.webp",
        ["Beats Studio Pro USB-C"] = "p65-beats-studiopro.jpg",
        ["Sony WH-CH720N"] = "p66-sony-ch720n.jpg",
        ["Apple AirPods Max 2"] = "p67-airpods-max2.jpg",
        ["Apple AirPods 5"] = "p68-airpods5.jpg",
        ["Apple AirPods Pro 3"] = "p69-airpods-pro3.jpg",
        ["Samsung Galaxy Buds4 Pro"] = "p70-buds4pro.jpg",
        ["Samsung Galaxy Buds3 FE"] = "p71-buds3fe.jpg",
        ["Sony WF-1000XM6"] = "p72-sony-wf1000xm6.jpg",
        ["Sennheiser Momentum True Wireless 5"] = "p73-sennheiser-mtw5.webp",
        ["JBL Tour Pro 3"] = "p74-jbl-tourpro3.jpg",
        ["Soundcore Liberty 5 Pro"] = "p75-soundcore-l5pro.jpg",
        ["Huawei FreeBuds 7i"] = "p76-huawei-freebuds7i.jpg",
        ["Xiaomi Redmi Buds 8 Pro"] = "p77-redmi-buds8pro.jpg",
        ["ASUS ROG Pelta"] = "p78-rog-pelta.jpg",
        ["HyperX Cloud Flight 2"] = "p79-hyperx-cf2.jpg",
        ["Razer Barracuda X Chroma"] = "p80-razer-barracuda-x-chroma.jpg",
        ["Logitech G522 Lightspeed"] = "p81-logitech-g522.jpg",
        ["Corsair VOID MAX V2"] = "p82-corsair-void-max-v2.jpg",
        ["Shokz OpenSwim Pro"] = "p83-shokz-openswim-pro.jpg",
        ["Shokz OpenFit 2+"] = "p84-shokz-openfit2plus.jpg",
        ["Beats Powerbeats Pro 2"] = "p85-powerbeats-pro2.jpg",
        ["JBL Endurance Pace"] = "p86-jbl-endurance-pace.jpg",
        ["Sennheiser IE 200"] = "p87-sennheiser-ie200.jpg",
        ["Moondrop Chu III"] = "p88-moondrop-chu3.jpg",
        ["Moondrop Starfield III"] = "p89-moondrop-starfield3.jpg",
        ["Truthear Pure"] = "p90-truthear-pure.webp",
        ["7Hz x Crinacle Zero: 3"] = "p91-7hz-zero3.webp",
        ["Kefine Klean SV"] = "p92-kefine-klean-sv.webp",
        ["KZ ZS10 Pro 2"] = "p93-kz-zs10pro2.jpg",
        ["Kiwi Ears Orchestra II"] = "p94-kiwi-orchestra2.webp",
        ["ZiiGaat Doscinco"] = "p95-ziigaat-doscinco.webp",
        ["ThieAudio Hype 4 MKII"] = "p96-thieaudio-hype4-mk2.webp",
        ["Topping DX3 Pro+"] = "p97-topping-dx3proplus.webp",
        ["Fiio K11 R2R"] = "p98-fiio-k11-r2r.jpg",
        ["iFi ZEN Air DAC 2"] = "p99-ifi-zen-air-dac2.jpg",
        ["Moondrop Dawn Pro 2"] = "p100-moondrop-dawn-pro2.webp",
        ["Qudelix-5K"] = "p101-qudelix-5k.webp",
        ["HiBy R4"] = "p102-hiby-r4.webp",
        ["Shanling M0 Pura"] = "p103-shanling-m0-pura.jpg",
        ["Fiio Snowsky Disc"] = "p104-fiio-snowsky-disc.webp",
        ["SpinFit CP145 Eartips"] = "p105-spinfit-cp145.jpg",
        ["Azla SednaEarfit Origin Eartips"] = "p106-azla-origin.jpg",
        ["Đệm Pad Tai Nghe Sony WH-1000XM5"] = "p107-pad-sony-xm5.jpg",
        ["Tangzu Tang Sancai Eartips"] = "p108-tangzu-tangsancai.jpg",
        ["Sony WH-CH520"] = "p109-sony-wh-ch520.jpg",
        ["Beats Solo 4"] = "p110-beats-solo-4.jpg",
        ["JBL Live 680NC"] = "p111-jbl-live-680nc.jpg",
        ["Marshall Milton A.N.C."] = "p112-marshall-milton-a-n-c.jpg",
        ["Sony MDR-ZX110AP"] = "p113-sony-mdr-zx110ap.jpg",
        ["JBL Tune 520BT"] = "p114-jbl-tune-520bt.jpg",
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

sealed class DatabaseHealthCheck : IHealthCheck
{
    private readonly AppDbContext _db;
    public DatabaseHealthCheck(AppDbContext db) => _db = db;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var ok = await _db.Database.CanConnectAsync(cancellationToken);
            return ok
                ? HealthCheckResult.Healthy("Database reachable.")
                : HealthCheckResult.Unhealthy("Database unreachable.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Database health check failed.", ex);
        }
    }
}



