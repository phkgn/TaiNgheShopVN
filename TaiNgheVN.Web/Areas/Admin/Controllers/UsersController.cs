using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class UsersController : Controller
{
    private readonly UserManager<AppUser> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly AppDbContext _db;
    private const int PageSize = 10;

    public UsersController(UserManager<AppUser> userManager, RoleManager<IdentityRole> roleManager, AppDbContext db)
    {
        _userManager = userManager;
        _roleManager = roleManager;
        _db = db;
    }

    // Helper: get current admin's user ID
    private string CurrentUserId => _userManager.GetUserId(User)!;

    // Helper: check if this is the last admin account
    private async Task<bool> IsLastAdminAsync(string userId)
    {
        var admins = await _userManager.GetUsersInRoleAsync("Admin");
        return admins.Count <= 1 && admins.Any(a => a.Id == userId);
    }

    // GET: /Admin/Users?page=1&q=search
    public async Task<IActionResult> Index(int page = 1, string? q = null)
    {
        IQueryable<AppUser> query = _userManager.Users;

        if (!string.IsNullOrWhiteSpace(q))
        {
            var search = q.Trim().ToLower();
            query = query.Where(u =>
                u.Email!.ToLower().Contains(search) ||
                u.FullName.ToLower().Contains(search));
        }

        var totalUsers = await query.CountAsync();
        var totalPages = (int)Math.Ceiling(totalUsers / (double)PageSize);
        page = Math.Max(1, Math.Min(page, Math.Max(1, totalPages)));

        var users = await query
            .OrderBy(u => u.Email)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        var currentUserId = CurrentUserId;
        var items = new List<UserListItemViewModel>();
        foreach (var user in users)
        {
            var roles = await _userManager.GetRolesAsync(user);
            items.Add(new UserListItemViewModel
            {
                Id = user.Id,
                Email = user.Email ?? "",
                FullName = user.FullName,
                Roles = roles,
                IsLockedOut = user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow,
                LockoutEnd = user.LockoutEnd,
                IsSelf = user.Id == currentUserId
            });
        }

        var vm = new UserListViewModel
        {
            Users = items,
            CurrentPage = page,
            TotalPages = totalPages,
            TotalUsers = totalUsers,
            SearchQuery = q
        };

        return View(vm);
    }

    // GET: /Admin/Users/Create
    public async Task<IActionResult> Create()
    {
        ViewBag.Roles = await _roleManager.Roles.OrderBy(r => r.Name).Select(r => r.Name!).ToListAsync();
        return View(new CreateUserViewModel());
    }

    // POST: /Admin/Users/Create
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateUserViewModel model)
    {
        if (!ModelState.IsValid)
        {
            ViewBag.Roles = await _roleManager.Roles.OrderBy(r => r.Name).Select(r => r.Name!).ToListAsync();
            return View(model);
        }

        // Check if email already exists
        var existingUser = await _userManager.FindByEmailAsync(model.Email);
        if (existingUser != null)
        {
            ModelState.AddModelError("Email", "Email này đã được sử dụng.");
            ViewBag.Roles = await _roleManager.Roles.OrderBy(r => r.Name).Select(r => r.Name!).ToListAsync();
            return View(model);
        }

        var user = new AppUser
        {
            UserName = model.Email,
            Email = model.Email,
            FullName = model.FullName,
            Address = model.Address,
            PhoneNumber = model.PhoneNumber,
            EmailConfirmed = true
        };

        var result = await _userManager.CreateAsync(user, model.Password);
        if (!result.Succeeded)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError("", error.Description);
            ViewBag.Roles = await _roleManager.Roles.OrderBy(r => r.Name).Select(r => r.Name!).ToListAsync();
            return View(model);
        }

        // Assign role
        if (!string.IsNullOrEmpty(model.Role))
        {
            await _userManager.AddToRoleAsync(user, model.Role);
        }

        TempData["Success"] = $"Đã tạo tài khoản {user.Email} thành công.";
        return RedirectToAction(nameof(Index));
    }

    // GET: /Admin/Users/EditRole/{userId}
    public async Task<IActionResult> EditRole(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return NotFound();

        var userRoles = await _userManager.GetRolesAsync(user);
        var allRoles = await _roleManager.Roles.OrderBy(r => r.Name).ToListAsync();

        var vm = new EditRoleViewModel
        {
            UserId = user.Id,
            Email = user.Email ?? "",
            FullName = user.FullName,
            Roles = allRoles.Select(r => new RoleCheckboxItem
            {
                RoleName = r.Name!,
                IsSelected = userRoles.Contains(r.Name!)
            }).ToList()
        };

        return View(vm);
    }

    // POST: /Admin/Users/EditRole/{userId}
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditRole(EditRoleViewModel model)
    {
        var user = await _userManager.FindByIdAsync(model.UserId);
        if (user is null) return NotFound();

        var currentRoles = await _userManager.GetRolesAsync(user);
        var selectedRoles = model.Roles
            .Where(r => r.IsSelected)
            .Select(r => r.RoleName)
            .ToList();

        // --- Constraint: Cannot remove Admin role from self ---
        if (model.UserId == CurrentUserId && currentRoles.Contains("Admin") && !selectedRoles.Contains("Admin"))
        {
            TempData["Error"] = "Bạn không thể tự xóa quyền Admin của chính mình.";
            return RedirectToAction(nameof(Index));
        }

        // --- Constraint: Must keep at least 1 admin ---
        if (currentRoles.Contains("Admin") && !selectedRoles.Contains("Admin"))
        {
            if (await IsLastAdminAsync(model.UserId))
            {
                TempData["Error"] = "Hệ thống phải có ít nhất 1 tài khoản Admin. Không thể xoá quyền Admin của người dùng này.";
                return RedirectToAction(nameof(Index));
            }
        }

        // Remove unselected roles
        var rolesToRemove = currentRoles.Except(selectedRoles).ToList();
        if (rolesToRemove.Any())
            await _userManager.RemoveFromRolesAsync(user, rolesToRemove);

        // Add newly selected roles
        var rolesToAdd = selectedRoles.Except(currentRoles).ToList();
        if (rolesToAdd.Any())
            await _userManager.AddToRolesAsync(user, rolesToAdd);

        // Thu hồi cookie/session cũ khi đổi quyền
        if (rolesToRemove.Any() || rolesToAdd.Any())
            await _userManager.UpdateSecurityStampAsync(user);

        TempData["Success"] = $"Đã cập nhật vai trò cho {user.Email}.";
        return RedirectToAction(nameof(Index));
    }

    // POST: /Admin/Users/ToggleLock/{userId}
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleLock(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return NotFound();

        // --- Constraint: Cannot lock yourself ---
        if (userId == CurrentUserId)
        {
            TempData["Error"] = "Bạn không thể khoá tài khoản của chính mình.";
            return RedirectToAction(nameof(Index));
        }

        // --- Constraint: Cannot lock the last admin ---
        var userRoles = await _userManager.GetRolesAsync(user);
        bool isCurrentlyLocked = user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow;

        if (!isCurrentlyLocked && userRoles.Contains("Admin"))
        {
            if (await IsLastAdminAsync(userId))
            {
                TempData["Error"] = "Không thể khoá tài khoản Admin cuối cùng.";
                return RedirectToAction(nameof(Index));
            }
        }

        if (isCurrentlyLocked)
        {
            // Unlock
            await _userManager.SetLockoutEndDateAsync(user, null);
            TempData["Success"] = $"Đã mở khoá tài khoản {user.Email}.";
        }
        else
        {
            // Lock + thu hồi ngay SecurityStamp để đá session cũ
            await _userManager.SetLockoutEnabledAsync(user, true);
            await _userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100));
            await _userManager.UpdateSecurityStampAsync(user);
            TempData["Success"] = $"Đã khoá tài khoản {user.Email}.";
        }

        return RedirectToAction(nameof(Index));
    }

    // POST: /Admin/Users/Delete/{userId}
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return NotFound();

        // --- Constraint: Cannot delete yourself ---
        if (userId == CurrentUserId)
        {
            TempData["Error"] = "Bạn không thể xoá tài khoản của chính mình.";
            return RedirectToAction(nameof(Index));
        }

        // --- Constraint: Cannot delete the last admin ---
        var userRoles = await _userManager.GetRolesAsync(user);
        if (userRoles.Contains("Admin") && await IsLastAdminAsync(userId))
        {
            TempData["Error"] = "Không thể xoá tài khoản Admin cuối cùng. Hệ thống phải có ít nhất 1 Admin.";
            return RedirectToAction(nameof(Index));
        }

        // Clean up related data before delete (EF cascade handles Reviews, Wishlist, Cart)
        // Orders have SetNull — they won't be deleted, just UserId becomes null
        var email = user.Email;

        var result = await _userManager.DeleteAsync(user);
        if (result.Succeeded)
        {
            TempData["Success"] = $"Đã xoá tài khoản {email}.";
        }
        else
        {
            TempData["Error"] = $"Không thể xoá tài khoản: {string.Join(", ", result.Errors.Select(e => e.Description))}";
        }

        return RedirectToAction(nameof(Index));
    }
}
