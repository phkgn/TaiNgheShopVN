using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Infrastructure.Data;
using TaiNgheVN.Web.Areas.Admin.Models;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Roles = "Admin")]
public class UsersController : Controller
{
    private readonly UserManager<AppUser> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly AppDbContext _db;
    private readonly AuditLogger _audit;
    private const int PageSize = 10;

    // Serializes all user/role/lock/delete mutations in this process so the
    // last-admin check and the resulting write cannot interleave.
    private static readonly SemaphoreSlim UserMutationGate = new(1, 1);

    public UsersController(UserManager<AppUser> userManager, RoleManager<IdentityRole> roleManager, AppDbContext db, AuditLogger audit)
    {
        _userManager = userManager;
        _roleManager = roleManager;
        _db = db;
        _audit = audit;
    }

    // Helper: get current admin's user ID
    private string CurrentUserId => _userManager.GetUserId(User)!;
    private string? CurrentUserName => User.Identity?.Name;

    // Helper: check if this is the last admin account
    private async Task<bool> IsLastAdminAsync(string userId)
    {
        var admins = await _userManager.GetUsersInRoleAsync("Admin");
        return admins.Count <= 1 && admins.Any(a => a.Id == userId);
    }

    private static bool HasRole(IEnumerable<string> roles, string role) =>
        roles.Contains(role, StringComparer.OrdinalIgnoreCase);

    private Task<List<string>> GetValidRoleNamesAsync() =>
        _roleManager.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => r.Name!).ToListAsync();

    private void AddIdentityErrors(IEnumerable<IdentityError> errors)
    {
        foreach (var error in errors)
            ModelState.AddModelError("", error.Description);
    }

    private async Task<EditRoleViewModel> BuildEditRoleViewModelAsync(
        string userId,
        string email,
        string fullName,
        IEnumerable<string> selectedRoles)
    {
        var selected = new HashSet<string>(selectedRoles, StringComparer.OrdinalIgnoreCase);
        var allRoles = await GetValidRoleNamesAsync();
        return new EditRoleViewModel
        {
            UserId = userId,
            Email = email,
            FullName = fullName,
            Roles = allRoles.Select(r => new RoleCheckboxItem
            {
                RoleName = r,
                IsSelected = selected.Contains(r)
            }).ToList()
        };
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
        var pager = AdminPagination.Create(page, totalUsers, PageSize);

        var users = await query
            .OrderBy(u => u.Email)
            .ThenBy(u => u.Id)
            .Skip(pager.Skip)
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
            CurrentPage = pager.Page,
            TotalPages = pager.TotalPages,
            TotalUsers = pager.TotalCount,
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
        var validRoles = await GetValidRoleNamesAsync();

        if (!ModelState.IsValid)
        {
            ViewBag.Roles = validRoles;
            return View(model);
        }

        var requestedRole = model.Role?.Trim();
        var canonicalRole = string.IsNullOrWhiteSpace(requestedRole)
            ? null
            : validRoles.FirstOrDefault(r => string.Equals(r, requestedRole, StringComparison.OrdinalIgnoreCase));

        if (canonicalRole is null)
        {
            ModelState.AddModelError(nameof(CreateUserViewModel.Role), "Vai trò đã chọn không tồn tại trong hệ thống.");
            ViewBag.Roles = validRoles;
            return View(model);
        }

        await UserMutationGate.WaitAsync();
        try
        {
            // Check if email already exists
            var existingUser = await _userManager.FindByEmailAsync(model.Email);
            if (existingUser != null)
            {
                ModelState.AddModelError("Email", "Email này đã được sử dụng.");
                ViewBag.Roles = validRoles;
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

            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync()
                : null;

            var result = await _userManager.CreateAsync(user, model.Password);
            if (!result.Succeeded)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                }
                AddIdentityErrors(result.Errors);
                ViewBag.Roles = validRoles;
                return View(model);
            }

            var addRoleResult = await _userManager.AddToRoleAsync(user, canonicalRole);
            if (!addRoleResult.Succeeded)
            {
                var errors = addRoleResult.Errors.ToList();
                if (tx is not null)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                }
                else
                {
                    // Non-relational provider fallback: remove the user created before the role failure.
                    var cleanupResult = await _userManager.DeleteAsync(user);
                    if (!cleanupResult.Succeeded)
                        errors.AddRange(cleanupResult.Errors);
                }

                AddIdentityErrors(errors);
                ViewBag.Roles = validRoles;
                return View(model);
            }

            _audit.AddLog("Create", "User", user.Id, null,
                new { Email = user.Email, Role = canonicalRole, FullName = user.FullName },
                CurrentUserId, CurrentUserName);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();

            TempData["Success"] = $"Đã tạo tài khoản {user.Email} thành công.";
            return RedirectToAction(nameof(Index));
        }
        finally
        {
            UserMutationGate.Release();
        }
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
        if (model is null) return BadRequest();

        var user = await _userManager.FindByIdAsync(model.UserId);
        if (user is null) return NotFound();

        var email = user.Email ?? model.Email;
        var fullName = user.FullName;

        if (!ModelState.IsValid)
            return View(await BuildEditRoleViewModelAsync(user.Id, email, fullName, Array.Empty<string>()));

        if (model.Roles is null || model.Roles.Count == 0 || !model.Roles.Any(r => r.IsSelected))
        {
            ModelState.AddModelError("", "Vui lòng chọn ít nhất một vai trò.");
            return View(await BuildEditRoleViewModelAsync(user.Id, email, fullName, Array.Empty<string>()));
        }

        var validRoles = await GetValidRoleNamesAsync();
        var selectedRoles = new List<string>();
        var unknownRoles = new List<string>();

        foreach (var postedRole in model.Roles.Where(r => r.IsSelected))
        {
            var requestedRole = postedRole.RoleName?.Trim();
            var canonicalRole = string.IsNullOrWhiteSpace(requestedRole)
                ? null
                : validRoles.FirstOrDefault(r => string.Equals(r, requestedRole, StringComparison.OrdinalIgnoreCase));

            if (canonicalRole is null)
            {
                unknownRoles.Add(string.IsNullOrWhiteSpace(requestedRole) ? "(trống)" : requestedRole);
                continue;
            }

            if (!selectedRoles.Contains(canonicalRole, StringComparer.OrdinalIgnoreCase))
                selectedRoles.Add(canonicalRole);
        }

        if (unknownRoles.Count > 0)
        {
            ModelState.AddModelError("", $"Vai trò không hợp lệ: {string.Join(", ", unknownRoles)}.");
            return View(await BuildEditRoleViewModelAsync(user.Id, email, fullName, selectedRoles));
        }

        await UserMutationGate.WaitAsync();
        try
        {
            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;

            // Re-read inside the gate/transaction so concurrent demotions cannot both pass the guard.
            user = await _userManager.FindByIdAsync(model.UserId);
            if (user is null) return NotFound();

            email = user.Email ?? email;
            fullName = user.FullName;

            var currentRoles = await _userManager.GetRolesAsync(user);

            // --- Constraint: Cannot remove Admin role from self ---
            if (model.UserId == CurrentUserId
                && HasRole(currentRoles, "Admin")
                && !HasRole(selectedRoles, "Admin"))
            {
                TempData["Error"] = "Bạn không thể tự xóa quyền Admin của chính mình.";
                return RedirectToAction(nameof(Index));
            }

            // --- Constraint: Must keep at least 1 admin ---
            if (HasRole(currentRoles, "Admin")
                && !HasRole(selectedRoles, "Admin")
                && await IsLastAdminAsync(user.Id))
            {
                TempData["Error"] = "Hệ thống phải có ít nhất 1 tài khoản Admin. Không thể xoá quyền Admin của người dùng này.";
                return RedirectToAction(nameof(Index));
            }

            var originalRoles = currentRoles.ToList();
            var rolesToRemove = currentRoles
                .Where(r => !HasRole(selectedRoles, r))
                .ToList();
            var rolesToAdd = selectedRoles
                .Where(r => !HasRole(currentRoles, r))
                .ToList();

            if (rolesToRemove.Count == 0 && rolesToAdd.Count == 0)
            {
                TempData["Success"] = $"Đã cập nhật vai trò cho {user.Email}.";
                return RedirectToAction(nameof(Index));
            }

            var errors = new List<IdentityError>();

            // Add new roles first so a failed add cannot strip the user's existing roles.
            if (rolesToAdd.Count > 0)
            {
                var addResult = await _userManager.AddToRolesAsync(user, rolesToAdd);
                if (!addResult.Succeeded)
                    errors.AddRange(addResult.Errors);
            }

            if (errors.Count == 0 && rolesToRemove.Count > 0)
            {
                var removeResult = await _userManager.RemoveFromRolesAsync(user, rolesToRemove);
                if (!removeResult.Succeeded)
                    errors.AddRange(removeResult.Errors);
            }

            // Thu hồi cookie/session cũ khi đổi quyền
            if (errors.Count == 0)
            {
                var stampResult = await _userManager.UpdateSecurityStampAsync(user);
                if (!stampResult.Succeeded)
                    errors.AddRange(stampResult.Errors);
            }

            if (errors.Count > 0)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                }
                else
                {
                    // Non-relational provider fallback: best-effort restore of the original roles.
                    var actualRoles = await _userManager.GetRolesAsync(user);
                    var addedRoles = actualRoles.Where(r => !HasRole(originalRoles, r)).ToList();
                    if (addedRoles.Count > 0)
                    {
                        var undoAdd = await _userManager.RemoveFromRolesAsync(user, addedRoles);
                        if (!undoAdd.Succeeded)
                            errors.AddRange(undoAdd.Errors);
                    }

                    var missingRoles = originalRoles.Where(r => !HasRole(actualRoles, r)).ToList();
                    if (missingRoles.Count > 0)
                    {
                        var undoRemove = await _userManager.AddToRolesAsync(user, missingRoles);
                        if (!undoRemove.Succeeded)
                            errors.AddRange(undoRemove.Errors);
                    }
                }

                AddIdentityErrors(errors);
                return View(await BuildEditRoleViewModelAsync(user.Id, email, fullName, originalRoles));
            }

            _audit.AddLog("Update", "User", user.Id,
                new { Roles = originalRoles.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList() },
                new { Roles = selectedRoles.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList() },
                CurrentUserId, CurrentUserName);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();

            TempData["Success"] = $"Đã cập nhật vai trò cho {user.Email}.";
            return RedirectToAction(nameof(Index));
        }
        finally
        {
            UserMutationGate.Release();
        }
    }

    // POST: /Admin/Users/ToggleLock/{userId}
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleLock(string userId)
    {
        await UserMutationGate.WaitAsync();
        try
        {
            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;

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

            if (!isCurrentlyLocked && HasRole(userRoles, "Admin"))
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
                var unlockResult = await _userManager.SetLockoutEndDateAsync(user, null);
                if (!unlockResult.Succeeded)
                {
                    TempData["Error"] = $"Không thể mở khoá tài khoản: {string.Join(", ", unlockResult.Errors.Select(e => e.Description))}";
                    return RedirectToAction(nameof(Index));
                }
            }
            else
            {
                // Lock + thu hồi ngay SecurityStamp để đá session cũ
                var enableResult = await _userManager.SetLockoutEnabledAsync(user, true);
                if (!enableResult.Succeeded)
                {
                    TempData["Error"] = $"Không thể khoá tài khoản: {string.Join(", ", enableResult.Errors.Select(e => e.Description))}";
                    return RedirectToAction(nameof(Index));
                }

                var lockResult = await _userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100));
                if (!lockResult.Succeeded)
                {
                    TempData["Error"] = $"Không thể khoá tài khoản: {string.Join(", ", lockResult.Errors.Select(e => e.Description))}";
                    return RedirectToAction(nameof(Index));
                }

                var stampResult = await _userManager.UpdateSecurityStampAsync(user);
                if (!stampResult.Succeeded)
                {
                    TempData["Error"] = $"Đã khoá tài khoản nhưng không thể thu hồi phiên cũ: {string.Join(", ", stampResult.Errors.Select(e => e.Description))}";
                    return RedirectToAction(nameof(Index));
                }
            }

            _audit.AddLog("Update", "User", user.Id,
                new { IsLocked = isCurrentlyLocked },
                new { IsLocked = !isCurrentlyLocked },
                CurrentUserId, CurrentUserName);
            await _db.SaveChangesAsync();
            if (tx is not null) await tx.CommitAsync();

            TempData["Success"] = isCurrentlyLocked
                ? $"Đã mở khoá tài khoản {user.Email}."
                : $"Đã khoá tài khoản {user.Email}.";
            return RedirectToAction(nameof(Index));
        }
        finally
        {
            UserMutationGate.Release();
        }
    }

    // POST: /Admin/Users/Delete/{userId}
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string userId)
    {
        await UserMutationGate.WaitAsync();
        try
        {
            await using var tx = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
                : null;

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
            if (HasRole(userRoles, "Admin") && await IsLastAdminAsync(userId))
            {
                TempData["Error"] = "Không thể xoá tài khoản Admin cuối cùng. Hệ thống phải có ít nhất 1 Admin.";
                return RedirectToAction(nameof(Index));
            }

            // Clean up related data before delete (EF cascade handles Reviews, Wishlist, Cart)
            // Orders have SetNull — they won't be deleted, just UserId becomes null
            var email = user.Email;

            // Restrict FKs referencing AppUser cannot be cascaded or nulled, so deleting a
            // customer with return requests or point ledger entries would throw DbUpdateException.
            if (await _db.ReturnRequests.AnyAsync(r => r.UserId == userId)
                || await _db.PointTransactions.AnyAsync(p => p.UserId == userId))
            {
                TempData["Error"] = "Không thể xoá tài khoản vì người dùng đã có yêu cầu trả hàng hoặc giao dịch điểm. Vui lòng khoá tài khoản thay vì xoá.";
                return RedirectToAction(nameof(Index));
            }

            IdentityResult result;
            try
            {
                result = await _userManager.DeleteAsync(user);
            }
            catch (DbUpdateException)
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync();
                    _db.ChangeTracker.Clear();
                }
                TempData["Error"] = "Không thể xoá tài khoản do còn dữ liệu liên quan. Vui lòng khoá tài khoản thay vì xoá.";
                return RedirectToAction(nameof(Index));
            }

            if (result.Succeeded)
            {
                _audit.AddLog("Delete", "User", user.Id,
                    new { Email = email, Roles = userRoles.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList() },
                    null,
                    CurrentUserId, CurrentUserName);
                await _db.SaveChangesAsync();
                if (tx is not null) await tx.CommitAsync();
                TempData["Success"] = $"Đã xoá tài khoản {email}.";
            }
            else
            {
                TempData["Error"] = $"Không thể xoá tài khoản: {string.Join(", ", result.Errors.Select(e => e.Description))}";
            }

            return RedirectToAction(nameof(Index));
        }
        finally
        {
            UserMutationGate.Release();
        }
    }
}
