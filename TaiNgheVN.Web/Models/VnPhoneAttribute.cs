using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using TaiNgheVN.Core.Validation;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// Validate số điện thoại VN (10-11 chữ số, bắt đầu bằng 0) dùng chung cho
/// server-side ModelState và unobtrusive client validation (data-val-vnphone).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public class VnPhoneAttribute : ValidationAttribute, IClientModelValidator
{
    public VnPhoneAttribute() : base("Số điện thoại không hợp lệ (VD: 0901234567).") { }

    public override bool IsValid(object? value) => VnPhone.IsValid(value as string);

    public void AddValidation(ClientModelValidationContext context)
    {
        var error = FormatErrorMessage(context.ModelMetadata.GetDisplayName());
        context.Attributes.TryAdd("data-val", "true");
        context.Attributes.TryAdd("data-val-vnphone", error);
    }
}
