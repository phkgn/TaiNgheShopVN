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
using TaiNgheVN.Core.Interfaces.Ai;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Infrastructure.Repositories;
using TaiNgheVN.Infrastructure.Services;
using TaiNgheVN.Infrastructure.Services.Ai;
using TaiNgheVN.Web.Services;
using TaiNgheVN.Web.Services.Ai;
using TaiNgheVN.Web.Services.ProductImport;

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

// ----- Database (hỗ trợ Sqlite mặc định và SqlServer; mỗi provider có bộ EF Migrations riêng) -----
var configuredProvider = builder.Configuration.GetValue<string>("DatabaseProvider");
var provider = string.IsNullOrWhiteSpace(configuredProvider) ? "Sqlite" : configuredProvider.Trim();
var connectionStringSection = builder.Configuration.GetConnectionString("DefaultConnection");

if (string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
{
    var sqliteConnectionString = DatabaseConnectionResolver.ResolveSqliteConnectionString(
        connectionStringSection,
        appBaseDirectory);
    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseSqlite(sqliteConnectionString, o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
               .AddInterceptors(new SqlitePragmaConnectionInterceptor()));
}
else if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
{
    var sqlServerConnectionString = DatabaseConnectionResolver.ResolveSqlServerConnectionString(connectionStringSection);
    // Controllers/Identity/DatabaseHealthCheck inject AppDbContext; resolve the SQL Server
    // implementation (SqlServerAppDbContext) so startup Migrate() applies the SQL Server migrations.
    builder.Services.AddDbContext<AppDbContext, SqlServerAppDbContext>(options =>
        options.UseSqlServer(sqlServerConnectionString, o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
}
else
{
    throw new NotSupportedException(
        $"DatabaseProvider='{provider}' không được hỗ trợ. Chỉ hỗ trợ: Sqlite, SqlServer.");
}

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
        TaiNgheVN.Web.Services.SecurityGuards.IsJsonOrAjaxRequest(req);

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

// ----- Payment gateways (VietQR bank transfer) -----
builder.Services.Configure<TaiNgheVN.Core.Models.VietQrOptions>(builder.Configuration.GetSection(TaiNgheVN.Core.Models.VietQrOptions.SectionName));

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
builder.Services.AddSingleton<TaiNgheVN.Web.Services.BackgroundEmailQueue>();
builder.Services.AddSingleton<TaiNgheVN.Web.Services.IBackgroundEmailQueue>(sp =>
    sp.GetRequiredService<TaiNgheVN.Web.Services.BackgroundEmailQueue>());
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<TaiNgheVN.Web.Services.BackgroundEmailQueue>());
builder.Services.AddScoped<TaiNgheVN.Web.Services.Checkout.CheckoutPricingService>();
builder.Services.AddScoped(sp => new TaiNgheVN.Web.Services.Checkout.CheckoutOrderPlacementService(
    sp.GetRequiredService<TaiNgheVN.Infrastructure.Data.AppDbContext>(),
    sp.GetRequiredService<TaiNgheVN.Core.Interfaces.IOrderRepository>(),
    sp.GetRequiredService<TaiNgheVN.Web.Services.StockService>(),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TaiNgheVN.Core.Models.PaymentOptions>>().Value,
    sp.GetService<TimeProvider>() ?? TimeProvider.System,
    sp.GetRequiredService<ILogger<TaiNgheVN.Web.Services.Checkout.CheckoutOrderPlacementService>>()));
builder.Services.AddScoped(sp => new TaiNgheVN.Web.Services.Checkout.CheckoutNotificationService(
    sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<TaiNgheVN.Web.Hubs.AdminHub>>(),
    sp.GetRequiredService<TaiNgheVN.Core.Interfaces.IEmailSender>(),
    sp.GetService<TaiNgheVN.Web.Services.IBackgroundEmailQueue>(),
    sp.GetService<TimeProvider>() ?? TimeProvider.System,
    sp.GetRequiredService<ILogger<TaiNgheVN.Web.Services.Checkout.CheckoutNotificationService>>()));

// ----- Perf: compression + caching + CSS/JS bundling -----
builder.Services.AddResponseCompression(o => { o.EnableForHttps = true; });
builder.Services.AddResponseCaching();
builder.Services.AddMemoryCache();
builder.Services.AddWebOptimizer(pipeline =>
{
    pipeline.AddCssBundle("/css/storefront.bundle.css",
        "css/site.css",
        "css/tokens.css",
        "css/palettes.css",
        "css/base.css",
        "css/components.css",
        "css/storefront.css",
        "css/page-transition.css",
        "css/ai-chat.css");
});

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
builder.Services.AddScoped<TaiNgheVN.Web.Services.DbCartService>();
builder.Services.AddScoped<ICartService>(sp => sp.GetRequiredService<TaiNgheVN.Web.Services.DbCartService>());
builder.Services.AddScoped<TaiNgheVN.Web.Services.StockService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.AuditLogger>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.PendingOrderExpiryService>();
builder.Services.AddHostedService<TaiNgheVN.Web.Services.PendingOrderExpiryHostedService>();
builder.Services.AddScoped<TaiNgheVN.Web.Services.ReportExporter>();
builder.Services.AddScoped<ProductImportPreviewStore>();
builder.Services.AddScoped<ProductImportService>();

// ----- AI Assistant (Agentic RAG): embeddings, Qdrant, LLM client, retrieval & vector sync worker -----
builder.Services.Configure<TaiNgheVN.Core.Models.AiAssistantOptions>(
    builder.Configuration.GetSection(TaiNgheVN.Core.Models.AiAssistantOptions.SectionName));
builder.Services.PostConfigure<TaiNgheVN.Core.Models.AiAssistantOptions>(o =>
{
    if (string.IsNullOrWhiteSpace(o.DeepSeekApiKey))
        o.DeepSeekApiKey = builder.Configuration["DeepSeek:ApiKey"] ?? string.Empty;
});
builder.Services.AddHttpClient<IEmbeddingService, OllamaEmbeddingService>(c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddHttpClient<IVectorStore, QdrantVectorStore>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<FakeLlmClient>();
builder.Services.AddHttpClient<DeepSeekClient>(c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddScoped<ILlmClient>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TaiNgheVN.Core.Models.AiAssistantOptions>>().Value;
    return opts.UseFakeLlm ? sp.GetRequiredService<FakeLlmClient>() : sp.GetRequiredService<DeepSeekClient>();
});
builder.Services.AddSingleton<AiDocumentBuilder>();
builder.Services.AddScoped<IHybridProductRetrievalService, HybridProductRetrievalService>();
builder.Services.AddScoped<IPolicyRetrievalService, PolicyRetrievalService>();
builder.Services.AddScoped<VectorIndexingService>();
builder.Services.AddHostedService<VectorSyncBackgroundService>();
builder.Services.AddScoped<IAiRoleResolver, AiRoleResolver>();
builder.Services.AddScoped<IAiToolRegistry, AiToolRegistry>();
builder.Services.AddScoped<AgenticRagOrchestrator>();

builder.Services.AddScoped<TaiNgheVN.Web.Services.ProductSuggestionService>();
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
builder.Services.AddServerSideBlazor(options =>
{
    options.DetailedErrors = builder.Environment.IsDevelopment();
});

var app = builder.Build();

// ----- Auto-migrate & seed on startup (always, to preserve data across restarts) -----
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var dataSource = db.Database.GetDbConnection().DataSource;
    var resolvedProvider = db.Database.IsSqlServer() ? "SqlServer" : db.Database.IsSqlite() ? "Sqlite" : db.Database.ProviderName;
    Console.WriteLine($"[Database] Provider: {resolvedProvider}, Data Source: {dataSource}");
    db.Database.Migrate();          // Chỉ áp dụng migration mới, KHÔNG xóa dữ liệu cũ
    if (db.Database.IsSqlite())
    {
        // WAL + busy_timeout giảm lỗi SQLITE_BUSY khi nhiều request ghi đồng thời
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;");
    }

    // Seed roles and users (idempotent – chỉ tạo nếu chưa có)
    await TaiNgheVN.Web.Data.AppDataSeeder.SeedAsync(scope.ServiceProvider);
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
app.UseWebOptimizer();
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
// are self-hosted, and form-action keeps OAuth origins for POST -> 302 redirects.
var formActionOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "'self'",
    "https://accounts.google.com",
    "https://www.facebook.com",
    "https://m.facebook.com",
    "https://web.facebook.com"
};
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
        && !ctx.Request.Path.StartsWithSegments("/_blazor")
        && !ctx.Request.Path.StartsWithSegments("/_framework")
        && ctx.Request.Headers.XRequestedWith != "XMLHttpRequest"
        && !ctx.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase),
    branch => branch.UseStatusCodePagesWithReExecute("/Home/Error", "?code={0}"));

app.UseRouting();

app.UseAuthentication();
app.UseRateLimiter();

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
app.MapBlazorHub();

app.Run();
