using TaiNgheVN.Core.Validation;
using TaiNgheVN.Web.Models;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// ISSUE-CART-010: single shipping/address validation and normalization pipeline shared by
/// CheckoutController.PlaceOrder (form) and PlaceOrderJson (JSON). It owns trim-before-length
/// bounds (ViewModel + UserAddress/DB-016 constants), VnPhone message, address composition,
/// catalog province/district/ward resolution and address consistency checks so both entrypoints
/// cannot drift apart again.
/// </summary>
public sealed record CheckoutShippingFieldError(string Field, string Message);

public sealed record CheckoutShippingInput(
    string? ShippingName,
    string? ShippingProvince,
    string? ShippingDistrict,
    string? ShippingWard,
    string? ShippingDetail,
    string? ShippingAddress,
    string? ShippingPhone);

public sealed record CheckoutShippingTextResult(
    string ShippingName,
    string? ShippingProvince,
    string? ShippingDistrict,
    string? ShippingWard,
    string? ShippingDetail,
    string ShippingAddress,
    string ShippingPhone,
    IReadOnlyList<CheckoutShippingFieldError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public sealed record CheckoutShippingLocationResult(
    ShippingLocationResolution Resolution,
    string? ShippingProvince,
    string? ShippingDistrict,
    string? ShippingWard,
    bool AddressConsistent,
    IReadOnlyList<CheckoutShippingFieldError> Errors)
{
    public bool IsValid => Errors.Count == 0;
    public bool IsValidForQuote => Resolution.IsValid && AddressConsistent;
}

public static class CheckoutShippingValidation
{
    public static string ComposeAddress(string? detail, string? ward, string? district, string? province)
    {
        var parts = new[] { detail, ward, district, province }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim());
        return string.Join(", ", parts);
    }

    private static string? TrimToNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim();
    }

    public static CheckoutShippingTextResult NormalizeAndValidateText(CheckoutShippingInput input)
    {
        var name = (input.ShippingName ?? string.Empty).Trim();
        var province = TrimToNull(input.ShippingProvince);
        var district = TrimToNull(input.ShippingDistrict);
        var ward = TrimToNull(input.ShippingWard);
        var detail = TrimToNull(input.ShippingDetail);
        var address = (input.ShippingAddress ?? string.Empty).Trim();
        var phone = (input.ShippingPhone ?? string.Empty).Trim();

        // Compose the flat address from structured parts only when the client omitted it.
        if (address.Length == 0)
            address = ComposeAddress(detail, ward, district, province);

        var errors = new List<CheckoutShippingFieldError>();

        if (name.Length == 0)
            errors.Add(new(nameof(CheckoutViewModel.ShippingName), CheckoutViewModel.ShippingNameRequiredMessage));
        else if (name.Length > CheckoutViewModel.ShippingNameMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingName), CheckoutViewModel.ShippingNameMaxLengthMessage));

        if (address.Length == 0)
            errors.Add(new(nameof(CheckoutViewModel.ShippingAddress), CheckoutViewModel.ShippingAddressRequiredMessage));
        else if (address.Length > CheckoutViewModel.ShippingAddressMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingAddress), CheckoutViewModel.ShippingAddressMaxLengthMessage));

        if ((detail?.Length ?? 0) > CheckoutViewModel.ShippingDetailMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingDetail), CheckoutViewModel.ShippingDetailMaxLengthMessage));

        if ((province?.Length ?? 0) > CheckoutViewModel.ShippingProvinceMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingProvince), CheckoutViewModel.ShippingProvinceMaxLengthMessage));

        if ((district?.Length ?? 0) > CheckoutViewModel.ShippingDistrictMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingDistrict), CheckoutViewModel.ShippingDistrictMaxLengthMessage));

        if ((ward?.Length ?? 0) > CheckoutViewModel.ShippingWardMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingWard), CheckoutViewModel.ShippingWardMaxLengthMessage));

        if (phone.Length == 0)
            errors.Add(new(nameof(CheckoutViewModel.ShippingPhone), CheckoutViewModel.ShippingPhoneRequiredMessage));
        else if (phone.Length > CheckoutViewModel.ShippingPhoneMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingPhone), CheckoutViewModel.ShippingPhoneMaxLengthMessage));
        else if (!VnPhone.IsValid(phone))
            errors.Add(new(nameof(CheckoutViewModel.ShippingPhone), VnPhone.ValidationMessage));

        return new CheckoutShippingTextResult(name, province, district, ward, detail, address, phone, errors);
    }

    public static CheckoutShippingLocationResult ValidateLocation(
        VnLocationsService locations, CheckoutShippingTextResult text)
    {
        var resolution = locations.ResolveProvinceDistrict(text.ShippingProvince, text.ShippingDistrict);
        var errors = new List<CheckoutShippingFieldError>();

        if (!resolution.IsValid)
        {
            AddLocationErrors(resolution, errors);
            return new(resolution, text.ShippingProvince, text.ShippingDistrict, text.ShippingWard, false, errors);
        }

        bool IsConsistent(string? value)
            => resolution.Province is not null
               && resolution.District is not null
               && locations.IsAddressConsistent(resolution.Province, resolution.District, value);

        var addressConsistent = IsConsistent(text.ShippingAddress) && IsConsistent(text.ShippingDetail);
        if (!addressConsistent)
        {
            errors.Add(new(nameof(CheckoutViewModel.ShippingAddress), ShippingLocationMessages.AddressMismatch));
            return new(resolution, text.ShippingProvince, text.ShippingDistrict, text.ShippingWard, false, errors);
        }

        var province = resolution.Province!.Name;
        var district = resolution.District!.Name;
        var ward = text.ShippingWard;
        if (string.IsNullOrWhiteSpace(ward))
        {
            ward = null;
        }
        else
        {
            var matchedWard = locations.MatchWard(resolution.District, ward);
            if (matchedWard is not null)
            {
                ward = matchedWard.Name;
            }
            else if (!IsConsistent(ward))
            {
                // Ward chứa Tỉnh/Quận khác (vd "Tỉnh Hà Giang", "Quận 1") → mismatch.
                errors.Add(new(nameof(CheckoutViewModel.ShippingAddress), ShippingLocationMessages.AddressMismatch));
            }
            else
            {
                errors.Add(new(nameof(CheckoutViewModel.ShippingWard), ShippingLocationMessages.WardInvalid));
            }
        }

        // Canonical catalog names must still fit the DB/ViewModel bounds before persisting.
        if (province.Length > CheckoutViewModel.ShippingProvinceMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingProvince), CheckoutViewModel.ShippingProvinceMaxLengthMessage));
        if (district.Length > CheckoutViewModel.ShippingDistrictMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingDistrict), CheckoutViewModel.ShippingDistrictMaxLengthMessage));
        if (ward is not null && ward.Length > CheckoutViewModel.ShippingWardMaxLength)
            errors.Add(new(nameof(CheckoutViewModel.ShippingWard), CheckoutViewModel.ShippingWardMaxLengthMessage));

        var recheckConsistent = IsConsistent(text.ShippingAddress) && IsConsistent(text.ShippingDetail);
        if (!recheckConsistent
            && !errors.Any(e => e.Field == nameof(CheckoutViewModel.ShippingAddress)
                && e.Message == ShippingLocationMessages.AddressMismatch))
        {
            errors.Add(new(nameof(CheckoutViewModel.ShippingAddress), ShippingLocationMessages.AddressMismatch));
        }

        return new(resolution, province, district, ward, recheckConsistent, errors);
    }

    private static void AddLocationErrors(ShippingLocationResolution resolution, List<CheckoutShippingFieldError> errors)
    {
        switch (resolution.Error)
        {
            case ShippingLocationError.ProvinceRequired:
            case ShippingLocationError.ProvinceInvalid:
                errors.Add(new(
                    nameof(CheckoutViewModel.ShippingProvince),
                    resolution.ErrorMessage ?? ShippingLocationMessages.ProvinceInvalid));
                if (resolution.Error == ShippingLocationError.ProvinceRequired)
                {
                    errors.Add(new(
                        nameof(CheckoutViewModel.ShippingDistrict),
                        ShippingLocationMessages.DistrictRequired));
                }
                break;
            case ShippingLocationError.DistrictRequired:
            case ShippingLocationError.DistrictInvalid:
                errors.Add(new(
                    nameof(CheckoutViewModel.ShippingDistrict),
                    resolution.ErrorMessage ?? ShippingLocationMessages.DistrictInvalid));
                break;
        }
    }
}
