using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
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

    public AccountController(
        UserManager<AppUser> userManager,
        SignInManager<AppUser> signInManager,
        AppDbContext db,
        DbCartService cartService,
        Services.StockService stock)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _db = db;
        _cartService = cartService;
        _stock = stock;
    }

    // ===== LOGIN =====
    [HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Products");

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var result = await _signInManager.PasswordSignInAsync(
            model.Email, model.Password, model.RememberMe, lockoutOnFailure: true);

        if (result.Succeeded)
        {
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
                "Tài khoản đã bị khóa tạm thời do đăng nhập sai quá nhiều lần. Vui lòng thử lại sau 5 phút.");
        }
        else
        {
            ModelState.AddModelError(string.Empty, "Email hoặc mật khẩu không đúng.");
        }

        return View(model);
    }

    // ===== REGISTER =====
    [HttpGet]
    public IActionResult Register(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Products");

        return View(new RegisterViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var user = new AppUser
        {
            UserName = model.Email,
            Email = model.Email,
            FullName = model.FullName,
            Address = model.Address,
            PhoneNumber = model.PhoneNumber,
            MembershipPoints = 0,
            EmailConfirmed = true // Skip email confirmation for simplicity
        };

        var result = await _userManager.CreateAsync(user, model.Password);

        if (result.Succeeded)
        {
            await _userManager.AddToRoleAsync(user, "Customer");
            await _signInManager.SignInAsync(user, isPersistent: false);

            // Merge anonymous session cart into the new user's DB cart
            _cartService.MergeSessionCartIntoDb();

            TempData["Success"] = $"Chào mừng {model.FullName}! Tài khoản đã được tạo thành công.";

            if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                return Redirect(model.ReturnUrl);
            return RedirectToAction("Index", "Products");
        }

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
            ModelState.AddModelError(string.Empty, msg);
        }

        return View(model);
    }

    // ===== LOGOUT =====
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await _signInManager.SignOutAsync();
        TempData["Success"] = "Đã đăng xuất thành công.";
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
            MembershipLevelName = MembershipHelper.GetDisplayName(user.MembershipLevel),
            MembershipBadgeClass = MembershipHelper.GetBadgeClass(user.MembershipLevel),
            DiscountPercent = user.DiscountPercent,
            PointsToNextLevel = MembershipHelper.PointsToNextLevel(user.MembershipPoints),
            TotalOrders = orders.Count,
            TotalSpent = orders.Sum(o => o.DiscountedTotal),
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

    // ===== ACCESS DENIED =====
    [HttpGet]
    public IActionResult AccessDenied()
    {
        return View();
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
        return View(order);
    }

    // POST: Account/CancelOrder — user tự hủy khi Pending
    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelOrder(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        var order = await _db.Orders.Include(o => o.OrderItems).FirstOrDefaultAsync(o => o.Id == id && o.UserId == user!.Id);
        if (order is null) return NotFound();
        if (order.Status != OrderStatus.Pending)
        {
            TempData["Error"] = "Chỉ hủy được đơn đang chờ xác nhận.";
            return RedirectToAction(nameof(OrderDetails), new { id });
        }
        // Hoàn stock + thu hồi điểm/coupon đã cộng khi đặt đơn (ghi StockLog CancelReturn)
        await _stock.ReturnOnCancelAsync(order, user?.FullName ?? user?.Email ?? "customer", user?.Id);
        if (order.PointsEarned > 0 && user is not null)
            user.MembershipPoints = Math.Max(0, user.MembershipPoints - order.PointsEarned);
        if (!string.IsNullOrEmpty(order.CouponCode))
        {
            var coupon = await _db.Coupons.FirstOrDefaultAsync(c => c.Code == order.CouponCode);
            if (coupon is not null && coupon.TimesUsed > 0) coupon.TimesUsed--;
        }
        order.Status = OrderStatus.Cancelled;
        await _db.SaveChangesAsync();
        TempData["Success"] = $"Đã hủy đơn #{id}.";
        return RedirectToAction(nameof(MyOrders));
    }

    // POST: Account/Reorder — mua lại đơn cũ
    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reorder(int id)
    {
        var user = await _userManager.GetUserAsync(User);
        var order = await _db.Orders.Include(o => o.OrderItems).ThenInclude(oi => oi.Product).FirstOrDefaultAsync(o => o.Id == id && o.UserId == user!.Id);
        if (order is null) return NotFound();
        int added = 0;
        foreach (var oi in order.OrderItems)
        {
            var p = await _db.Products.Include(x => x.Variants).FirstOrDefaultAsync(x => x.Id == oi.ProductId);
            if (p is null) continue;
            int stock = oi.VariantId > 0 ? (p.Variants.FirstOrDefault(v => v.Id == oi.VariantId)?.Stock ?? 0) : p.Stock;
            if (stock <= 0) continue;
            long price = oi.VariantId > 0 ? (p.Variants.FirstOrDefault(v => v.Id == oi.VariantId) switch { { PriceType: "base" } => p.CurrentPrice, { PriceType: "extra" } vv => p.CurrentPrice + vv.ExtraPrice, var v2 => v2?.Price ?? p.CurrentPrice }) : p.CurrentPrice;
            _cartService.AddItem(p.Id, p.Name, price, p.ImageUrl, Math.Min(oi.Quantity, stock), oi.VariantId, oi.VariantInfo);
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
        await _userManager.ResetAuthenticatorKeyAsync(user);
        var key = await _userManager.GetAuthenticatorKeyAsync(user);
        var uri = $"otpauth://totp/TaiNgheVN:{user.Email}?secret={key}&issuer=TaiNgheVN&digits=6";
        using var qrGen = new QRCoder.QRCodeGenerator();
        var qrData = qrGen.CreateQrCode(uri, QRCoder.QRCodeGenerator.ECCLevel.Q);
        var svg = new QRCoder.SvgQRCode(qrData).GetGraphic(pixelsPerModule: 6);
        ViewBag.QrDataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
        ViewBag.SharedKey = key;
        return View();
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> EnableAuthenticator(string code)
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));
        var valid = await _userManager.VerifyTwoFactorTokenAsync(user, _userManager.Options.Tokens.AuthenticatorTokenProvider, code?.Replace(" ", "") ?? "");
        if (!valid)
        {
            TempData["Error"] = "Mã xác thực sai. Thử lại.";
            return RedirectToAction(nameof(EnableAuthenticator));
        }
        await _userManager.SetTwoFactorEnabledAsync(user, true);
        var recovery = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8);
        TempData["RecoveryCodes"] = string.Join(" ", recovery ?? Enumerable.Empty<string>());
        TempData["Success"] = "Đã bật xác thực 2 bước!";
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
    public async Task<IActionResult> DisableTwoFactor()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is not null) await _userManager.SetTwoFactorEnabledAsync(user, false);
        TempData["Success"] = "Đã tắt xác thực 2 bước.";
        return RedirectToAction(nameof(TwoFactor));
    }

    [Authorize, HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetRecoveryCodes()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null) return RedirectToAction(nameof(Login));
        var recovery = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 8);
        TempData["RecoveryCodes"] = string.Join(" ", recovery ?? Enumerable.Empty<string>());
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
    public async Task<IActionResult> LoginWith2fa(string code, bool rememberMe, string? returnUrl, bool rememberMachine = false)
    {
        var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null) return RedirectToAction(nameof(Login));
        code = (code ?? "").Replace(" ", "");
        var result = await _signInManager.TwoFactorAuthenticatorSignInAsync(code, rememberMe, rememberMachine);
        if (result.Succeeded)
        {
            _cartService.MergeSessionCartIntoDb();
            TempData["Success"] = "Đăng nhập thành công!";
            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)) return Redirect(returnUrl);
            return RedirectToAction("Index", "Products");
        }
        if (result.IsLockedOut)
        {
            ModelState.AddModelError(string.Empty, "Sai quá nhiều lần — tài khoản tạm khóa 5 phút.");
            return View();
        }
        // Thử mã recovery
        var recovery = await _signInManager.TwoFactorRecoveryCodeSignInAsync(code);
        if (recovery.Succeeded)
        {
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
}
