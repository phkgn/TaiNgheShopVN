using System.ComponentModel.DataAnnotations;

namespace TaiNgheVN.Core.Validation;

/// <summary>
/// Server-side VN phone validation (10-11 digits, starts with 0) shared by Core entities such as
/// UserAddress. The Web layer derives from this attribute to add unobtrusive client validation
/// (data-val-vnphone) for MVC view models/entities without putting ASP.NET Core dependencies in Core.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public class VnPhoneAttribute : ValidationAttribute
{
    public VnPhoneAttribute() : base(VnPhone.ValidationMessage) { }

    public override bool IsValid(object? value) => VnPhone.IsValid(value as string);
}
