using Microsoft.EntityFrameworkCore;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Validation;
using TaiNgheVN.Infrastructure.Data;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// ISSUE-PRICING-001: chuyển AppUser.Address cũ và các UserAddress thiếu Province/District
/// sang địa chỉ có cấu trúc (Tỉnh/Quận/Phường chuẩn theo VnLocationsService) để checkout
/// tính đúng vùng phí thay vì rơi về mức 30.000₫ "Toàn quốc".
/// Idempotent: chạy lại không nhân đôi và không sửa các dòng đã có đủ Province/District.
/// </summary>
public static class LegacyAddressMigrator
{
    public static async Task<int> MigrateAsync(AppDbContext db, VnLocationsService locations)
    {
        var changed = 0;

        var users = await db.Users
            .Where(u => u.Address != null && u.Address != "")
            .Select(u => new { u.Id, u.Address, u.PhoneNumber, u.FullName })
            .ToListAsync();

        var userIdsWithAddress = (await db.UserAddresses
            .Select(a => a.UserId)
            .Distinct()
            .ToListAsync()).ToHashSet(StringComparer.Ordinal);

        foreach (var user in users)
        {
            if (userIdsWithAddress.Contains(user.Id)) continue;
            // ISSUE-CART-006: không migrate địa chỉ cũ có SĐT không hợp lệ theo rule VnPhone.
            if (!VnPhone.IsValid(user.PhoneNumber)) continue;

            var parsed = locations.ParseAddress(user.Address);
            db.UserAddresses.Add(new UserAddress
            {
                UserId = user.Id,
                ReceiverName = user.FullName ?? string.Empty,
                Phone = user.PhoneNumber!.Trim(),
                Province = parsed?.ProvinceName,
                District = parsed?.DistrictName,
                Ward = parsed?.Ward,
                Detail = string.IsNullOrWhiteSpace(parsed?.Detail) ? user.Address!.Trim() : parsed!.Detail,
                IsDefault = true
            });
            userIdsWithAddress.Add(user.Id);
            changed++;
        }

        // Backfill các UserAddress đã được migrate bởi bản cũ (Province/District null nhưng Detail
        // chứa đủ địa chỉ) hoặc dữ liệu legacy nhập tay dạng chuỗi.
        var incomplete = await db.UserAddresses
            .Where(a => a.Province == null || a.Province == "" || a.District == null || a.District == "")
            .ToListAsync();
        if (incomplete.Count > 0)
        {
            var userAddressMap = users.ToDictionary(u => u.Id, u => u.Address, StringComparer.Ordinal);
            foreach (var address in incomplete)
            {
                var parsed = locations.ParseAddress(address.FullAddress);
                if (parsed is null || parsed.District is null)
                {
                    if (userAddressMap.TryGetValue(address.UserId, out var legacyUserAddress))
                        parsed = locations.ParseAddress(legacyUserAddress);
                }
                if (parsed is null) continue;

                var rowChanged = false;
                if (address.Province != parsed.ProvinceName)
                {
                    address.Province = parsed.ProvinceName;
                    rowChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(parsed.DistrictName) && address.District != parsed.DistrictName)
                {
                    address.District = parsed.DistrictName;
                    rowChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(parsed.Ward) && address.Ward != parsed.Ward)
                {
                    address.Ward = parsed.Ward;
                    rowChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(parsed.Detail) && address.Detail != parsed.Detail)
                {
                    address.Detail = parsed.Detail;
                    rowChanged = true;
                }
                if (rowChanged) changed++;
            }
        }

        if (changed > 0) await db.SaveChangesAsync();
        return changed;
    }
}
