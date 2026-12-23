using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Pricing;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Controllers;

public class AccountController : Controller
{
    private readonly UserManager<AppUser> _userManager;
    private readonly SignInManager<AppUser> _signInManager;
    private readonly AppDbContext _db;
    private readonly DbCartService _cartService;
    private readonly Services.StockService _stock;
    private readonly Core.Interfaces.IEmailSender _emailSender;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AccountController> _logger;

    public AccountController(
        UserManager<AppUser> userManager,
        SignInManager<AppUser> signInManager,
        AppDbContext db,
        DbCartService cartService,
        Services.StockService stock,
        Core.Interfaces.IEmailSender emailSender,
        IConfiguration configuration,
        ILogger<AccountController> logger)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _db = db;
        _cartService = cartService;
        _stock = stock;
        _emailSender = emailSender;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// ISSUE-AUTH-004: rotate the Identity SecurityStamp so already-issued JWT Bearer tokens
    /// (and other cookie sessions) are revoked. Callers keeping the current interactive
    /// session must call RefreshSignInAsync afterwards to re-issue a cookie with the new stamp.
    /// </summary>
    private async Task<bool> RotateSecurityStampAsync(AppUser user)
    {
        var result = await _userManager.UpdateSecurityStampAsync(user);
        if (!result.Succeeded)
        {
            _logger.LogWarning("Could not rotate security stamp for user {UserId}: {Errors}",
                user.Id, string.Join(", ", result.Errors.Select(e => e.Description)));
            return false;
        }
        return true;
    }

    /// <summary>
    /// ISSUE-AUTH-005: authenticator enrollment/secret display is protected by a short-lived
    /// step-up marker set only after the current password was re-confirmed.
    /// </summary>
    private const string EnableTwoFactorStepUpKeyPrefix = "2fa-enable-stepup:";
    private static readonly TimeSpan EnableTwoFactorStepUpLifetime = TimeSpan.FromMinutes(5);

    private ISession? TryGetSession()
    {
        try
        {
            return HttpContext?.Session;
        }
        catch (InvalidOperationException)
        {
            // Session is not configured for this request (e.g. unit-test context).
            return null;
        }
    }

    private const string SessionUserIdKey = "SessionUserId";

    /// <summary>
    /// ISSUE-CART-002: Session is browser-scoped (30-minute idle cookie) and survives sign-out.
    /// Bind it to the signed-in account and drop all user-scoped state left by a different account
    /// (e.g. a shared browser whose previous auth cookie expired without a logout POST) before the
    /// new user's session cart merge / coupon usage. Guest state (no owner yet) stays intact so a
    /// guest cart/coupon applied before the first login still carries into that login.
    /// </summary>
    private void PrepareSessionForSignedInUser(string? userId)
    {
        var session = TryGetSession();
        if (session is null || !session.IsAvailable) return;

        if (string.IsNullOrEmpty(userId))
            userId = HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return;

        var previousUserId = session.GetString(SessionUserIdKey);
        if (!string.IsNullOrEmpty(previousUserId)
            && !string.Equals(previousUserId, userId, StringComparison.Ordinal))
        {
            // Different account on the same browser session: wipe coupon keys, leftover session
            // cart, idempotency/2FA scratch keys. Persisted DB carts are untouched.
            session.Clear();
        }

        session.SetString(SessionUserIdKey, userId);
    }

    private bool HasFreshEnableTwoFactorStepUp(AppUser user)
    {
        var session = TryGetSession();
        if (session is null || !session.IsAvailable) return false;
        var raw = session.GetString(EnableTwoFactorStepUpKeyPrefix + user.Id);
        if (!long.TryParse(raw, out var issuedAtUnix)) return false;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return issuedAtUnix <= nowUnix && nowUnix - issuedAtUnix <= (long)EnableTwoFactorStepUpLifetime.TotalSeconds;
    }

    private void MarkEnableTwoFactorStepUp(AppUser user)
    {
        var session = TryGetSession();
        if (session is null || !session.IsAvailable) return;
        session.SetString(EnableTwoFactorStepUpKeyPrefix + user.Id, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
    }

    private void ClearEnableTwoFactorStepUp(AppUser user)
    {
        var session = TryGetSession();
        if (session is null || !session.IsAvailable) return;
        session.Remove(EnableTwoFactorStepUpKeyPrefix + user.Id);
    }

    private async Task LoadExternalProvidersAsync()
    {
        var schemes = await _signInManager.GetExternalAuthenticationSchemesAsync();
        ViewBag.ExternalProviders = schemes
            .Where(s => !string.IsNullOrWhiteSpace(s.Name) && !string.Equals(s.Name, "Bearer", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // ===== LOGIN =====
    [HttpGet]
    public async Task<IActionResult> Login(string? returnUrl = null, string? remoteError = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Products");

        if (!string.IsNullOrWhiteSpace(remoteError))
        {
            TempData["Error"] = "Bạn đã hủy đăng nhập bằng mạng xã hội hoặc xảy ra lỗi kết nối. Vui lòng thử lại.";
        }

        await LoadExternalProvidersAsync();
        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid)
        {
            await LoadExternalProvidersAsync();
            return View(model);
        }

        var result = await _signInManager.PasswordSignInAsync(
            model.Email, model.Password, model.RememberMe, lockoutOnFailure: true);

        if (result.Succeeded)
        {
            PrepareSessionForSignedInUser(null);
            // Merge anonymous session cart into the authenticated user's DB cart
            _cartService.MergeSessionCartIntoDb();

            TempData["Success"] = "Đăng nhập thành công!";
            if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                return Redirect(model.ReturnUrl);
            return RedirectToAction("Index", "Products");
        }

        if (result.RequiresTwoFactor)
        {
            return RedirectToAction(nameof(LoginWith2fa),
                new { returnUrl = model.ReturnUrl, rememberMe = model.RememberMe });
        }

        if (result.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty,
                "Tài khoản đã bị khóa do đăng nhập sai quá nhiều lần. Vui lòng thử lại sau hoặc liên hệ quản trị viên.");
        }
        else if (result.IsNotAllowed)
        {
            ModelState.AddModelError(string.Empty,
                "Email chưa được xác thực. Vui lòng kiểm tra hộp thư để xác thực tài khoản trước khi đăng nhập.");
        }
        else
        {
            ModelState.AddModelError(string.Empty, "Email hoặc mật khẩu không đúng.");
        }

        await LoadExternalProvidersAsync();
        return View(model);
    }

    // ===== EXTERNAL LOGIN (Google / Facebook OAuth) =====
    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ExternalLogin(string provider, string? returnUrl = null)
    {
        var schemes = await _signInManager.GetExternalAuthenticationSchemesAsync();
        var matched = schemes.FirstOrDefault(s =>
            string.Equals(s.Name, provider, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(s.Name, "Bearer", StringComparison.OrdinalIgnoreCase));

        if (matched is null)
        {
            TempData["Error"] = "Phương thức đăng nhập này chưa được kích hoạt.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var redirectUrl = Url.Action(nameof(ExternalLoginCallback), "Account", new { returnUrl });
        var properties = _signInManager.ConfigureExternalAuthenticationProperties(matched.Name, redirectUrl);
        return Challenge(properties, matched.Name);
    }

    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> ExternalLoginCallback(string? returnUrl = null, string? remoteError = null)
    {
        if (!string.IsNullOrWhiteSpace(remoteError))
        {
            TempData["Error"] = $"Lỗi đăng nhập từ nhà cung cấp: {remoteError}";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var info = await _signInManager.GetExternalLoginInfoAsync();
        if (info is null)
        {
            TempData["Error"] = "Không thể lấy thông tin đăng nhập từ mạng xã hội. Vui lòng thử lại.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var signInResult = await _signInManager.ExternalLoginSignInAsync(
            info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: false);

        if (signInResult.Succeeded)
        {
            PrepareSessionForSignedInUser(null);
            _cartService.MergeSessionCartIntoDb();
            TempData["Success"] = $"Đăng nhập bằng {info.LoginProvider} thành công!";
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);
            return RedirectToAction("Index", "Products");
        }

        if (signInResult.RequiresTwoFactor)
        {
            return RedirectToAction(nameof(LoginWith2fa), new { returnUrl, rememberMe = false });
        }

        if (signInResult.IsLockedOut)
        {
            TempData["Error"] = "Tài khoản của bạn đang bị khóa. Vui lòng liên hệ quản trị viên.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        if (signInResult.IsNotAllowed)
        {
            // Tôn trọng RequireConfirmedEmail (hoặc các điều kiện PreSignInCheck khác) của tài khoản đã liên kết.
            TempData["Error"] = "Email chưa được xác thực. Vui lòng kiểm tra hộp thư để xác thực tài khoản trước khi đăng nhập.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var email = info.Principal.FindFirstValue(ClaimTypes.Email)?.Trim();
        if (string.IsNullOrWhiteSpace(email))
        {
            TempData["Error"] = $"Tài khoản {info.LoginProvider} không chia sẻ địa chỉ email. Vui lòng cấp quyền email hoặc đăng ký bằng email trực tiếp.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        // Chỉ tin email khi provider xác thực (ví dụ Google email_verified). Nếu provider trả claim
        // xác thực là false thì từ chối; Google bắt buộc phải có claim này (fail-closed).
        if (!IsProviderEmailVerified(info))
        {
            TempData["Error"] = $"Không thể xác thực địa chỉ email từ {info.LoginProvider}. Vui lòng đăng ký hoặc đăng nhập bằng email trực tiếp.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var displayName = info.Principal.FindFirstValue(ClaimTypes.Name)?.Trim();
        if (string.IsNullOrWhiteSpace(displayName))
            displayName = email.Split('@')[0];

        // KHÔNG BAO GIỜ tự động liên kết theo email, tự set EmailConfirmed=true hay tự đăng nhập
        // vào một tài khoản local đã tồn tại mà chưa có liên kết external (chống pre-account-hijacking).
        var user = await _userManager.FindByEmailAsync(email);
        if (user is not null)
        {
            TempData["Error"] = $"Email này đã được sử dụng cho một tài khoản TaiNgheVN. Vì lý do bảo mật, không thể tự động liên kết đăng nhập {info.LoginProvider}. Vui lòng đăng nhập bằng mật khẩu hoặc đặt lại mật khẩu.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        user = new AppUser
        {
            UserName = email,
            Email = email,
            FullName = displayName.Length > 100 ? displayName[..100] : displayName,
            EmailConfirmed = false,
            MembershipPoints = 0
        };

        var createRes = await _userManager.CreateAsync(user);
        if (!createRes.Succeeded)
        {
            TempData["Error"] = "Không thể tạo tài khoản mới từ mạng xã hội. Vui lòng thử lại.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var roleRes = await _userManager.AddToRoleAsync(user, "Customer");
        if (!roleRes.Succeeded)
        {
            await _userManager.DeleteAsync(user);
            TempData["Error"] = "Không thể tạo tài khoản mới từ mạng xã hội. Vui lòng thử lại.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        var addLoginRes = await _userManager.AddLoginAsync(user, info);
        if (!addLoginRes.Succeeded)
        {
            await _userManager.DeleteAsync(user);
            TempData["Error"] = "Không thể liên kết tài khoản mạng xã hội. Vui lòng thử lại.";
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        // Tài khoản mới luôn bắt đầu ở trạng thái chưa xác thực email; tôn trọng RequireConfirmedEmail
        // thay vì bỏ qua bằng SignInAsync trực tiếp.
        if (_userManager.Options.SignIn.RequireConfirmedEmail)
        {
            var confirmationEmailSent = await SendConfirmationEmailAsync(user);
            if (confirmationEmailSent)
            {
                TempData["Success"] = "Tài khoản đã được tạo. Vui lòng kiểm tra email để xác thực trước khi đăng nhập.";
            }
            else
            {
                TempData["Error"] = "Tài khoản đã được tạo nhưng chưa thể gửi email xác thực. Vui lòng dùng chức năng \"Gửi lại email xác thực\" hoặc liên hệ hỗ trợ.";
            }
            return RedirectToAction(nameof(Login), new { returnUrl });
        }

        await _signInManager.SignInAsync(user, isPersistent: false);
        PrepareSessionForSignedInUser(user.Id);
        _cartService.MergeSessionCartIntoDb();

        TempData["Success"] = $"Chào mừng {user.FullName}! Đăng nhập bằng {info.LoginProvider} thành công.";
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);
        return RedirectToAction("Index", "Products");
    }

    private static readonly string[] EmailVerificationClaimTypes =
    {
        "email_verified",
        "verified_email",
        "emailVerified",
        "urn:google:email_verified"
    };

    private static bool IsProviderEmailVerified(ExternalLoginInfo info)
    {
        var verificationClaims = info.Principal
            .FindAll(c => EmailVerificationClaimTypes.Contains(c.Type, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (verificationClaims.Count == 0)
        {
            // Google luôn trả email_verified (được map trong Program.cs) nên thiếu claim nghĩa là fail-closed.
            // Facebook không cung cấp claim xác thực email nên chỉ áp dụng kiểm tra "khi có sẵn".
            return !string.Equals(info.LoginProvider, "Google", StringComparison.OrdinalIgnoreCase);
        }

        return verificationClaims.Any(c =>
            string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Value, "1", StringComparison.Ordinal));
    }

    // ===== REGISTER =====
    [HttpGet]
    public async Task<IActionResult> Register(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Products");

        await LoadExternalProvidersAsync();
        return View(new RegisterViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> Register(RegisterViewModel model)
    {
        if (!ModelState.IsValid)
        {
            await LoadExternalProvidersAsync();
            return View(model);
        }

        var requireConfirmedEmail = _configuration.GetValue("Identity:RequireConfirmedEmail", false);
        var user = new AppUser
        {
            UserName = model.Email,
            Email = model.Email,
            FullName = model.FullName,
            Address = model.Address,
            PhoneNumber = model.PhoneNumber,
            MembershipPoints = 0,
            EmailConfirmed = !requireConfirmedEmail
        };

        var result = await _userManager.CreateAsync(user, model.Password);

        if (result.Succeeded)
        {
            await _userManager.AddToRoleAsync(user, "Customer");

            if (requireConfirmedEmail)
            {
                var confirmationEmailSent = await SendConfirmationEmailAsync(user);
                if (confirmationEmailSent)
                {
                    TempData["Success"] = "Tài khoản đã được tạo. Vui lòng kiểm tra email để xác thực trước khi đăng nhập.";
                }
                else
                {
                    TempData["Error"] = "Tài khoản đã được tạo nhưng chưa thể gửi email xác thực. Vui lòng dùng chức năng \"Gửi lại email xác thực\" hoặc liên hệ hỗ trợ.";
                }
                return RedirectToAction(nameof(Login), new { returnUrl = model.ReturnUrl });
            }

            await _signInManager.SignInAsync(user, isPersistent: false);

            PrepareSessionForSignedInUser(user.Id);
            // Merge anonymous session cart into the new user's DB cart
            _cartService.MergeSessionCartIntoDb();

            TempData["Success"] = $"Chào mừng {model.FullName}! Tài khoản đã được tạo thành công.";

            if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                return Redirect(model.ReturnUrl);
            return RedirectToAction("Index", "Products");
        }

        var errorMessages = ModelState.Values
            .SelectMany(v => v.Errors)
            .Select(e => e.ErrorMessage)
            .ToHashSet();

        foreach (var error in result.Errors)
        {
            var msg = error.Code switch
            {
                "DuplicateEmail" or "DuplicateUserName" => "Email này đã được sử dụng.",
                "PasswordTooShort" => "Mật khẩu phải có ít nhất 6 ký tự.",
                "PasswordRequiresDigit" => "Mật khẩu phải có ít nhất 1 chữ số.",
                "PasswordRequiresLower" => "Mật khẩu phải có ít nhất 1 chữ thường.",
                "PasswordRequiresUpper" => "Mật khẩu phải có ít nhất 1 chữ hoa.",
                "PasswordRequiresNonAlphanumeric" => "Mật khẩu phải có ít nhất 1 ký tự đặc biệt (!@#$...).",
                _ => error.Description
            };
            // Identity trả cả DuplicateEmail và DuplicateUserName cho cùng email —
            // tránh hiển thị lặp cùng một câu.
            if (errorMessages.Add(msg))
                ModelState.AddModelError(string.Empty, msg);
        }

        await LoadExternalProvidersAsync();
        return View(model);
    }

    // ===== LOGOUT =====
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        // Thu hồi token mobile/API (JWT) cùng lúc với việc đăng xuất cookie hiện tại.
        var user = await _userManager.GetUserAsync(User);
        var stampRevoked = user is null || await RotateSecurityStampAsync(user);
        await _signInManager.SignOutAsync();

        // ISSUE-CART-002: SignOutAsync chỉ xoá auth cookie; Session (IdleTimeout 30 phút) vẫn sống
        // trên trình duyệt nên coupon/session cart/idempotency/2FA keys của user vừa logout sẽ
        // rò rỉ sang khách hoặc user kế tiếp. Xoá toàn bộ Session store — KHÔNG gọi
        // _cartService.ClearCart() vì nhánh authenticated sẽ xoá persisted DB cart (giỏ DB của
        // user phải được giữ lại cho lần đăng nhập sau).
        var session = TryGetSession();
        if (session is { IsAvailable: true })
            session.Clear();

        if (stampRevoked)
            TempData["Success"] = "Đã đăng xuất thành công.";
        else
            TempData["Error"] = "Đã đăng xuất nhưng không thể thu hồi token/phiên cũ. Vui lòng đăng xuất lại hoặc đổi mật khẩu.";
        return RedirectToAction("Index", "Products");
    }

    // ===== PROFILE =====
    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Profile()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        var orders = await _db.Orders
            .Where(o => o.UserId == user.Id)
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync();

        var model = new ProfileViewModel
        {
            FullName = user.FullName,
            Email = user.Email ?? string.Empty,
            Address = user.Address,
            PhoneNumber = user.PhoneNumber,
            MembershipPoints = user.MembershipPoints,
            PointsDebt = user.PointsDebt,
            MembershipLevelName = MembershipHelper.GetDisplayName(user.MembershipLevel),
            MembershipBadgeClass = MembershipHelper.GetBadgeClass(user.MembershipLevel),
            DiscountPercent = user.DiscountPercent,
            PointsToNextLevel = MembershipHelper.PointsToNextLevel(user.MembershipPoints),
            TotalOrders = orders.Count,
            TotalSpent = orders.Where(o => o.Status != OrderStatus.Cancelled).Sum(OrderMath.NetRevenue),
            RecentOrders = orders
        };

        return View(model);
    }

    [Authorize]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Profile(ProfileViewModel model)
    {
        // Remove read-only fields from validation
        ModelState.Remove(nameof(model.Email));
        ModelState.Remove(nameof(model.MembershipPoints));
        ModelState.Remove(nameof(model.PointsDebt));
        ModelState.Remove(nameof(model.MembershipLevelName));
        ModelState.Remove(nameof(model.MembershipBadgeClass));
        ModelState.Remove(nameof(model.DiscountPercent));
        ModelState.Remove(nameof(model.PointsToNextLevel));
        ModelState.Remove(nameof(model.TotalOrders));
        ModelState.Remove(nameof(model.TotalSpent));
        ModelState.Remove(nameof(model.RecentOrders));

        if (!ModelState.IsValid)
        {
            // Re-populate read-only fields
            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser != null)
            {
                model.Email = currentUser.Email ?? string.Empty;
                model.MembershipPoints = currentUser.MembershipPoints;
                model.PointsDebt = currentUser.PointsDebt;
                model.MembershipLevelName = MembershipHelper.GetDisplayName(currentUser.MembershipLevel);
                model.MembershipBadgeClass = MembershipHelper.GetBadgeClass(currentUser.MembershipLevel);
                model.DiscountPercent = currentUser.DiscountPercent;
                model.PointsToNextLevel = MembershipHelper.PointsToNextLevel(currentUser.MembershipPoints);
            }
            return View(model);
        }

        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        user.FullName = model.FullName;
        user.Address = model.Address;
        user.PhoneNumber = model.PhoneNumber;

        var result = await _userManager.UpdateAsync(user);
        if (result.Succeeded)
        {
            TempData["Success"] = "Thông tin cá nhân đã được cập nhật.";
        }
        else
        {
            TempData["Error"] = "Không thể cập nhật thông tin. Vui lòng thử lại.";
        }

        return RedirectToAction(nameof(Profile));
    }

    // ===== MY ORDERS =====
    [Authorize]
    [HttpGet]
    public async Task<IActionResult> MyOrders()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        var orders = await _db.Orders
            .Where(o => o.UserId == user.Id)
            .Include(o => o.OrderItems)
            .ThenInclude(oi => oi.Product)
            .OrderByDescending(o => o.OrderDate)
            .ToListAsync();

        return View(orders);
    }

    // ===== ACCESS DENIED (Stealth 404 — không lộ trang từ chối truy cập) =====
    [HttpGet]
    public IActionResult AccessDenied()
    {
        return NotFound();
    }

    // ===== ORDER DETAILS (Customer View) =====
    [Authorize]
    [HttpGet]
    public async Task<IActionResult> OrderDetails(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        var order = await _db.Orders
            .Include(o => o.OrderItems).ThenInclude(oi => oi.Product)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == user.Id);

        if (order is null) return NotFound();
        ViewData["ReturnEligibility"] = await ReturnEligibilityService.EvaluateAsync(_db, order);
        return View(order);
    }

    // POST: Account/CancelOrder — user tự hủy khi Pending và thanh toán COD.
    // Đơn Pending thanh toán trực tuyến (BankTransfer) có thể đang có giao dịch chờ xử lý;
    // không hủy tự động để tránh hoàn kho/coupon trong khi tiền có thể đã bị trừ.
    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelOrder(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        await using var tx = await _db.Database.BeginTransactionAsync();

        var updated = await _db.Orders
            .Where(o => o.Id == id && o.UserId == user.Id && o.Status == OrderStatus.Pending
                && o.PaymentMethod == PaymentMethod.COD
                && o.PaymentStatus == PaymentStatus.Unpaid
                && o.TransferNotifiedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, OrderStatus.Cancelled));

        if (updated == 0)
        {
            await tx.RollbackAsync();
            var existing = await _db.Orders
                .AsNoTracking()
                .Where(o => o.Id == id && o.UserId == user.Id)
                .Select(o => new { o.Status, o.PaymentMethod, o.PaymentStatus, o.TransferNotifiedAtUtc })
                .FirstOrDefaultAsync();
            if (existing is null) return NotFound();
            var transferNotified = existing.TransferNotifiedAtUtc.HasValue;
            var paymentBlocked = transferNotified
                || OrderCancellationPolicy.IsPendingOnlinePayment(existing.Status, existing.PaymentMethod)
                || (existing.Status == OrderStatus.Pending && existing.PaymentStatus != PaymentStatus.Unpaid);
            TempData["Error"] = transferNotified
                ? "Khách đã báo chuyển khoản cho đơn này nên chưa thể tự hủy. Vui lòng liên hệ bộ phận hỗ trợ để được đối soát/hoàn tiền."
                : paymentBlocked
                    ? "Đơn thanh toán trực tuyến/đã ghi nhận thanh toán nên chưa thể tự hủy. Vui lòng liên hệ bộ phận hỗ trợ để được đối soát/hoàn tiền."
                    : "Chỉ hủy được đơn COD đang chờ xác nhận.";
            return RedirectToAction(nameof(OrderDetails), new { id });
        }

        var order = await _db.Orders
            .AsNoTracking()
            .Include(o => o.OrderItems)
            .FirstOrDefaultAsync(o => o.Id == id && o.UserId == user.Id);
        if (order is null)
        {
            await tx.RollbackAsync();
            return NotFound();
        }

        var performedBy = string.IsNullOrWhiteSpace(user.FullName)
            ? (user.Email ?? "customer")
            : user.FullName;
        if (performedBy.Length > 100) performedBy = performedBy[..100];

        // Hoàn stock + trả lượt coupon (ghi StockLog CancelReturn).
        // Đơn Pending chưa từng cộng điểm thành viên (chỉ cộng khi Delivered), nên không trừ điểm.
        await _stock.ReturnOnCancelAsync(order, performedBy, user.Id);

        if (!string.IsNullOrEmpty(order.CouponCode))
        {
            // ISSUE-DB-018: đối soát TimesUsed theo đơn chưa hủy thực tế (cùng transaction).
            await CouponUsageReconciler.ReconcileCouponAsync(_db, order.CouponCode);
        }

        _db.OrderLogs.Add(new OrderLog
        {
            OrderId = order.Id,
            PerformedBy = performedBy,
            UserId = user.Id,
            OldStatus = OrderStatus.Pending,
            NewStatus = OrderStatus.Cancelled,
            Note = "Khách hàng tự hủy đơn."
        });

        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        // ISSUE-CATALOG-016: hoàn kho khi hủy đơn đổi EffectiveStock của suggest.
        CatalogSuggestCache.Invalidate(HttpContext);
        TempData["Success"] = $"Đã hủy đơn #{id}.";
        return RedirectToAction(nameof(MyOrders));
    }

    // POST: Account/Reorder — mua lại đơn cũ
    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reorder(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));
        var order = await _db.Orders.Include(o => o.OrderItems).ThenInclude(oi => oi.Product).FirstOrDefaultAsync(o => o.Id == id && o.UserId == user.Id);
        if (order is null) return NotFound();
        int added = 0;
        foreach (var oi in order.OrderItems)
        {
            if (oi.Quantity <= 0) continue;
            var p = await _db.Products.Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == oi.ProductId);
            if (p is null) continue;
            var oiVariantId = oi.VariantId ?? 0;
            // Sản phẩm có biến thể nhưng đơn cũ không có variantId (hoặc variant đã xóa/cleanup NULL
            // nhưng còn VariantInfo snapshot) → bỏ qua (không bán giá gốc/sale, không tạo cart line base-product).
            if (oiVariantId <= 0 && (p.Variants.Count > 0 || !string.IsNullOrWhiteSpace(oi.VariantInfo))) continue;
            var variant = oiVariantId > 0 ? p.Variants.FirstOrDefault(v => v.Id == oiVariantId) : null;
            int stock = oiVariantId > 0 ? (variant?.Stock ?? 0) : p.Stock;
            if (stock <= 0) continue;
            long price = CartPricing.ResolveUnitPrice(p, variant);
            if (price <= 0) continue;
            var qty = CartPricing.ClampToStock(oi.Quantity, stock);
            // DbCartService.AddItem đã tự xử lý trùng sản phẩm/biến thể (unique index UserCartId+ProductId)
            _cartService.AddItem(p.Id, p.Name, price, p.ImageUrl, qty, oiVariantId, variant != null ? $"{variant.Color} - {variant.OptionName}" : oi.VariantInfo);
            added++;
        }
        TempData["Success"] = added > 0 ? $"Đã thêm {added} món từ đơn #{id} vào giỏ." : "Sản phẩm trong đơn đã hết hàng.";
        return RedirectToAction("Index", "Cart");
    }

    // ===== TWO-FACTOR (authenticator app, không cần key ngoài) =====
    [Authorize, HttpGet]
    public async Task<IActionResult> TwoFactor()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));
        ViewBag.IsEnabled = await _userManager.GetTwoFactorEnabledAsync(user);
        ViewBag.RecoveryLeft = await _userManager.CountRecoveryCodesAsync(user);
        return View();
    }

    [Authorize, HttpGet]
    public async Task<IActionResult> EnableAuthenticator()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        // Không hiển thị lại QR/secret khi 2FA đã bật (tránh lộ TOTP secret qua session bị chiếm).
        if (await _userManager.GetTwoFactorEnabledAsync(user))
        {
            TempData["Info"] = "Xác thực 2 bước đang bật. Tắt 2FA trước nếu muốn thiết lập lại thiết bị.";
            return RedirectToAction(nameof(TwoFactor));
        }

        // Chỉ tạo khóa khi chưa có. Reset key mỗi lần GET sẽ làm authenticator đang dùng
        // (hoặc vừa quét QR) ngừng hoạt động ngay khi người dùng tải lại trang.
        // ISSUE-AUTH-005: chỉ sinh/hiển thị secret + QR sau khi xác nhận lại mật khẩu hiện tại (step-up).
        if (!HasFreshEnableTwoFactorStepUp(user))
        {
            ViewBag.StepUpVerified = false;
            return View();
        }

        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrEmpty(key))
        {
            await _userManager.ResetAuthenticatorKeyAsync(user);
            key = await _userManager.GetAuthenticatorKeyAsync(user);
        }

        var uri = $"otpauth://totp/TaiNgheVN:{user.Email}?secret={key}&issuer=TaiNgheVN&digits=6";
        using var qrGen = new QRCoder.QRCodeGenerator();
        var qrData = qrGen.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.Q);
        var svg = new QRCoder.SvgQRCode(qrData).GetGraphic(pixelsPerModule: 6);
        ViewBag.StepUpVerified = true;
        ViewBag.QrDataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
        ViewBag.SharedKey = key;
        return View();
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ConfirmEnableAuthenticatorPassword(string? currentPassword)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        if (await _userManager.GetTwoFactorEnabledAsync(user))
        {
            TempData["Info"] = "Xác thực 2 bước đang bật. Tắt 2FA trước nếu muốn thiết lập lại thiết bị.";
            return RedirectToAction(nameof(TwoFactor));
        }

        // ISSUE-AUTH-005: bắt buộc xác thực lại mật khẩu trước khi mở khóa QR/secret thiết lập 2FA.
        if (string.IsNullOrEmpty(currentPassword) || !await _userManager.CheckPasswordAsync(user, currentPassword))
        {
            TempData["Error"] = "Mật khẩu hiện tại không đúng. Không thể thiết lập xác thực 2 bước.";
            return RedirectToAction(nameof(EnableAuthenticator));
        }

        MarkEnableTwoFactorStepUp(user);
        return RedirectToAction(nameof(EnableAuthenticator));
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> EnableAuthenticator(string? code, string? currentPassword = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        // ISSUE-AUTH-005: bật 2FA là thay đổi cấu hình nhạy cảm — yêu cầu xác thực lại mật khẩu
        // hiện tại (gửi kèm POST này hoặc vừa xác nhận step-up trong phiên).
        var stepUpVerified = !string.IsNullOrEmpty(currentPassword)
            ? await _userManager.CheckPasswordAsync(user, currentPassword)
            : HasFreshEnableTwoFactorStepUp(user);
        if (!stepUpVerified)
        {
            TempData["Error"] = "Mật khẩu hiện tại không đúng. Không thể bật xác thực 2 bước.";
            return RedirectToAction(nameof(EnableAuthenticator));
        }

        var valid = await _userManager.VerifyTwoFactorTokenAsync(user, _userManager.Options.Tokens.AuthenticatorTokenProvider, code?.Replace(" ", "") ?? "");
        if (!valid)
        {
            TempData["Error"] = "Mã xác thực sai. Thử lại.";
            return RedirectToAction(nameof(EnableAuthenticator));
        }
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var recovery = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8);
        var stampRevoked = await RotateSecurityStampAsync(user);
        await _signInManager.RefreshSignInAsync(user);
        ClearEnableTwoFactorStepUp(user);
        TempData["RecoveryCodes"] = string.Join(" ", recovery ?? Enumerable.Empty<string>());
        if (stampRevoked)
            TempData["Success"] = "Đã bật xác thực 2 bước!";
        else
            TempData["Error"] = "Đã bật xác thực 2 bước nhưng không thể thu hồi token cũ. Vui lòng đăng xuất mọi thiết bị.";
        return RedirectToAction(nameof(ShowRecoveryCodes));
    }

    [Authorize, HttpGet]
    public IActionResult ShowRecoveryCodes()
    {
        if (TempData["RecoveryCodes"] is not string codes) return RedirectToAction(nameof(TwoFactor));
        ViewBag.Codes = codes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return View();
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DisableTwoFactor(string? currentPassword)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        // Bắt buộc xác thực lại mật khẩu hiện tại trước khi tắt 2FA (chống session hijacking tắt 2FA bằng 1 POST)
        if (string.IsNullOrEmpty(currentPassword) || !await _userManager.CheckPasswordAsync(user, currentPassword))
        {
            TempData["Error"] = "Mật khẩu hiện tại không đúng. Không thể tắt xác thực 2 bước.";
            return RedirectToAction(nameof(TwoFactor));
        }

        await _userManager.SetTwoFactorEnabledAsync(user, false);
        await _userManager.ResetAuthenticatorKeyAsync(user);
        await _userManager.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "RecoveryCodes");
        var stampRevoked = await RotateSecurityStampAsync(user);
        await _signInManager.RefreshSignInAsync(user);
        ClearEnableTwoFactorStepUp(user);

        if (stampRevoked)
            TempData["Success"] = "Đã tắt xác thực 2 bước.";
        else
            TempData["Error"] = "Đã tắt xác thực 2 bước nhưng không thể thu hồi token cũ. Vui lòng đăng xuất mọi thiết bị.";
        return RedirectToAction(nameof(TwoFactor));
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetRecoveryCodes(string? currentPassword = null)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        // ISSUE-AUTH-005: tạo lại mã recovery là thay đổi cấu hình 2FA nhạy cảm — yêu cầu xác thực lại mật khẩu hiện tại.
        if (string.IsNullOrEmpty(currentPassword) || !await _userManager.CheckPasswordAsync(user, currentPassword))
        {
            TempData["Error"] = "Mật khẩu hiện tại không đúng. Không thể tạo lại mã recovery.";
            return RedirectToAction(nameof(TwoFactor));
        }

        var recovery = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8);
        var stampRevoked = await RotateSecurityStampAsync(user);
        // Security stamp rotated, so refresh the auth cookie before redirecting;
        // otherwise the user is signed out and never sees the new codes.
        await _signInManager.RefreshSignInAsync(user);
        TempData["RecoveryCodes"] = string.Join(" ", recovery ?? Enumerable.Empty<string>());
        if (!stampRevoked)
            TempData["Error"] = "Đã tạo mã khôi phục mới nhưng không thể thu hồi token cũ. Vui lòng đăng xuất mọi thiết bị.";
        return RedirectToAction(nameof(ShowRecoveryCodes));
    }

    // ===== LOGIN bước 2 =====
    [HttpGet]
    public async Task<IActionResult> LoginWith2fa(string? returnUrl, bool rememberMe = false)
    {
        var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null) return RedirectToAction(nameof(Login));
        ViewBag.ReturnUrl = returnUrl;
        ViewBag.RememberMe = rememberMe;
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> LoginWith2fa(string? code, bool rememberMe, string? returnUrl, bool rememberMachine = false)
    {
        var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null) return RedirectToAction(nameof(Login));
        code = (code ?? "").Replace(" ", "");
        if (code.Length == 0)
        {
            // Identity throws ArgumentException on an empty recovery code — validate first.
            ModelState.AddModelError(string.Empty, "Vui lòng nhập mã xác thực.");
            ViewBag.ReturnUrl = returnUrl;
            ViewBag.RememberMe = rememberMe;
            return View();
        }
        var result = await _signInManager.TwoFactorAuthenticatorSignInAsync(code, rememberMe, rememberMachine);
        if (result.Succeeded)
        {
            PrepareSessionForSignedInUser(user?.Id);
            _cartService.MergeSessionCartIntoDb();
            TempData["Success"] = "Đăng nhập thành công!";
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
            return RedirectToAction("Index", "Products");
        }
        if (result.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty, "Sai quá nhiều lần — tài khoản đã bị khóa tạm thời. Vui lòng thử lại sau.");
            // Giữ lại hidden state để re-render không mất returnUrl/rememberMe
            ViewBag.ReturnUrl = returnUrl;
            ViewBag.RememberMe = rememberMe;
            return View();
        }
        // Thử mã recovery
        var recovery = await _signInManager.TwoFactorRecoveryCodeSignInAsync(code);
        if (recovery.Succeeded)
        {
            PrepareSessionForSignedInUser(user?.Id);
            _cartService.MergeSessionCartIntoDb();
            TempData["Success"] = "Đăng nhập bằng mã recovery. Hãy tạo mã mới trong Bảo mật.";
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
            return RedirectToAction("Index", "Products");
        }
        ModelState.AddModelError(string.Empty, "Mã xác thực không đúng.");
        ViewBag.ReturnUrl = returnUrl;
        ViewBag.RememberMe = rememberMe;
        return View();
    }

    // ===== CHANGE PASSWORD =====
    [Authorize, HttpGet]
    public IActionResult ChangePassword() => View(new ChangePasswordViewModel());

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));

        var result = await _userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
        if (result.Succeeded)
        {
            await _signInManager.RefreshSignInAsync(user);
            TempData["Success"] = "Đổi mật khẩu thành công.";
            return RedirectToAction(nameof(TwoFactor));
        }

        AddLocalizedIdentityErrors(result);
        return View(model);
    }

    // ===== FORGOT / RESET PASSWORD =====
    [AllowAnonymous, HttpGet]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var user = await _userManager.FindByEmailAsync(model.Email);
        // Luôn trả cùng thông báo để tránh lộ danh sách email đã đăng ký (account enumeration)
        if (user is not null)
        {
            // Không để lỗi gửi email (SMTP down/timeout) làm hỏng phản hồi; vẫn trả cùng trang xác nhận để chống enumeration.
            await SendPasswordResetEmailAsync(user);
        }

        return RedirectToAction(nameof(ForgotPasswordConfirmation));
    }

    [AllowAnonymous, HttpGet]
    public IActionResult ForgotPasswordConfirmation() => View();

    [AllowAnonymous, HttpGet]
    public IActionResult ResendEmailConfirmation() => View(new ResendEmailConfirmationViewModel());

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ResendEmailConfirmation(ResendEmailConfirmationViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var user = await _userManager.FindByEmailAsync(model.Email);
        if (user is not null && !await _userManager.IsEmailConfirmedAsync(user))
        {
            await SendConfirmationEmailAsync(user);
        }

        // Luôn trả cùng thông báo để tránh lộ email đã đăng ký (account enumeration).
        TempData["Info"] = "Nếu email tồn tại và chưa được xác thực, chúng tôi đã gửi lại liên kết xác thực. Vui lòng kiểm tra hộp thư (kể cả thư mục Spam).";
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous, HttpGet]
    public IActionResult ResetPassword(string? email, string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            TempData["Error"] = "Liên kết đặt lại mật khẩu không hợp lệ.";
            return RedirectToAction(nameof(ForgotPassword));
        }
        return View(new ResetPasswordViewModel { Email = email ?? string.Empty, Code = code });
    }

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("auth")]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var user = await _userManager.FindByEmailAsync(model.Email);
        if (user is null)
        {
            // Không tiết lộ email không tồn tại
            TempData["Success"] = "Nếu thông tin hợp lệ, mật khẩu của bạn đã được đặt lại. Vui lòng đăng nhập.";
            return RedirectToAction(nameof(Login));
        }

        string decodedToken;
        try
        {
            decodedToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(model.Code));
        }
        catch (FormatException)
        {
            ModelState.AddModelError(string.Empty, "Mã đặt lại mật khẩu không hợp lệ hoặc đã hết hạn.");
            return View(model);
        }

        var result = await _userManager.ResetPasswordAsync(user, decodedToken, model.NewPassword);
        if (result.Succeeded)
        {
            TempData["Success"] = "Đặt lại mật khẩu thành công. Vui lòng đăng nhập bằng mật khẩu mới.";
            return RedirectToAction(nameof(Login));
        }

        AddLocalizedIdentityErrors(result);
        return View(model);
    }

    // ===== CONFIRM EMAIL =====
    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> ConfirmEmail(string? userId, string? code)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(code))
        {
            ViewBag.Confirmed = false;
            ViewBag.Message = "Liên kết xác thực email không hợp lệ.";
            return View();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            ViewBag.Confirmed = false;
            ViewBag.Message = "Không tìm thấy tài khoản tương ứng.";
            return View();
        }

        try
        {
            var decodedToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(code));
            var result = await _userManager.ConfirmEmailAsync(user, decodedToken);
            ViewBag.Confirmed = result.Succeeded;
            ViewBag.Message = result.Succeeded
                ? "Email của bạn đã được xác thực thành công. Bạn có thể đăng nhập ngay bây giờ."
                : "Liên kết xác thực không hợp lệ hoặc đã hết hạn.";
        }
        catch (FormatException)
        {
            ViewBag.Confirmed = false;
            ViewBag.Message = "Mã xác thực không hợp lệ.";
        }

        return View();
    }

    private async Task<bool> SendConfirmationEmailAsync(AppUser user)
    {
        var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
        var encodedCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var confirmUrl = BuildAbsoluteActionUrl(nameof(ConfirmEmail), new { userId = user.Id, code = encodedCode });
        var safeName = WebUtility.HtmlEncode(user.FullName);
        var safeUrl = WebUtility.HtmlEncode(confirmUrl);
        var htmlBody = $"<p>Xin chào <strong>{safeName}</strong>,</p><p>Vui lòng nhấn vào liên kết sau để xác thực email của bạn:</p><p><a href=\"{safeUrl}\">{safeUrl}</a></p>";
        return await TrySendEmailAsync(user, "Xác thực email tài khoản TaiNgheVN", htmlBody, "confirmation");
    }

    private async Task<bool> SendPasswordResetEmailAsync(AppUser user)
    {
        var token = await _userManager.GeneratePasswordResetTokenAsync(user);
        var encodedCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        var resetUrl = BuildAbsoluteActionUrl(nameof(ResetPassword), new { email = user.Email, code = encodedCode });
        var safeName = WebUtility.HtmlEncode(user.FullName);
        var safeUrl = WebUtility.HtmlEncode(resetUrl);
        var htmlBody = $"<p>Xin chào <strong>{safeName}</strong>,</p><p>Bạn đã yêu cầu đặt lại mật khẩu. Nhấn vào liên kết sau để tiếp tục:</p><p><a href=\"{safeUrl}\">{safeUrl}</a></p><p>Nếu bạn không thực hiện yêu cầu này, hãy bỏ qua email này.</p>";
        return await TrySendEmailAsync(user, "Đặt lại mật khẩu tài khoản TaiNgheVN", htmlBody, "password reset");
    }

    private async Task<bool> TrySendEmailAsync(AppUser user, string subject, string htmlBody, string purpose)
    {
        try
        {
            await _emailSender.SendEmailAsync(user.Email!, subject, htmlBody);
            return true;
        }
        catch (Exception ex)
        {
            // Không log email/token/nội dung thư để tránh rò rỉ PII và token xác thực/đặt lại mật khẩu.
            _logger.LogWarning(ex, "Failed to send {EmailPurpose} email for user {UserId}", purpose, user.Id);
            return false;
        }
    }

    private string BuildAbsoluteActionUrl(string actionName, object routeValues)
    {
        var configuredBase = _configuration["Site:BaseUrl"]?.Trim().TrimEnd('/');
        var relative = Url.Action(actionName, "Account", routeValues) ?? "/";
        if (!string.IsNullOrEmpty(configuredBase))
            return configuredBase + relative;
        return Url.Action(actionName, "Account", routeValues, Request.Scheme) ?? relative;
    }

    private void AddLocalizedIdentityErrors(IdentityResult result)
    {
        foreach (var error in result.Errors)
        {
            var msg = error.Code switch
            {
                "PasswordMismatch" => "Mật khẩu hiện tại không đúng.",
                "InvalidToken" => "Liên kết hoặc mã xác thực không hợp lệ hoặc đã hết hạn.",
                "PasswordTooShort" => "Mật khẩu phải có ít nhất 6 ký tự.",
                "PasswordRequiresDigit" => "Mật khẩu phải có ít nhất 1 chữ số.",
                "PasswordRequiresLower" => "Mật khẩu phải có ít nhất 1 chữ thường.",
                "PasswordRequiresUpper" => "Mật khẩu phải có ít nhất 1 chữ hoa.",
                "PasswordRequiresNonAlphanumeric" => "Mật khẩu phải có ít nhất 1 ký tự đặc biệt (!@#$...).",
                _ => error.Description
            };
            ModelState.AddModelError(string.Empty, msg);
        }
    }
}
