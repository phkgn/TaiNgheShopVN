using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Web.Areas.Admin.Models;

/// <summary>Row item in Users/Index list.</summary>
public class UserListItemViewModel
{
    public string Id { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public IList<string> Roles { get; set; } = new List<string>();
    public bool IsLockedOut { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
    public bool IsSelf { get; set; }
}

/// <summary>Paginated list wrapper.</summary>
public class UserListViewModel
{
    public List<UserListItemViewModel> Users { get; set; } = new();
    public int CurrentPage { get; set; }
    public int TotalPages { get; set; }
    public int TotalUsers { get; set; }
    public string? SearchQuery { get; set; }
}

/// <summary>EditRole form.</summary>
public class EditRoleViewModel
{
    public string UserId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public List<RoleCheckboxItem> Roles { get; set; } = new();
}

public class RoleCheckboxItem
{
    public string RoleName { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
}

/// <summary>Create new user form.</summary>
public class CreateUserViewModel
{
    [Required(ErrorMessage = "Họ tên là bắt buộc.")]
    [StringLength(100, ErrorMessage = "Họ tên tối đa 100 ký tự.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Email là bắt buộc.")]
    [EmailAddress(ErrorMessage = "Email không hợp lệ.")]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Mật khẩu là bắt buộc.")]
    [StringLength(100, MinimumLength = 6, ErrorMessage = "Mật khẩu phải từ 6 ký tự.")]
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    [DataType(DataType.Password)]
    [Compare("Password", ErrorMessage = "Mật khẩu xác nhận không khớp.")]
    public string ConfirmPassword { get; set; } = string.Empty;

    [StringLength(300)]
    public string? Address { get; set; }

    [Phone(ErrorMessage = "Số điện thoại không hợp lệ.")]
    public string? PhoneNumber { get; set; }

    /// <summary>Selected role name.</summary>
    [Required(ErrorMessage = "Vui lòng chọn vai trò.")]
    public string Role { get; set; } = "Customer";
}
