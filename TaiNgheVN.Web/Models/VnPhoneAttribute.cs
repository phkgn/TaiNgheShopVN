using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using TaiNgheVN.Core.Validation;

namespace TaiNgheVN.Web.Models;

/// <summary>
/// Validate số điện thoại VN (10-11 chữ số, bắt đầu bằng 0) dùng chung cho
/// server-side ModelState và unobtrusive client validation (data-val-vnphone).
/// Kế thừa rule server-side ở Core để mọi tầng dùng cùng một định nghĩa VnPhone.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
public class VnPhoneAttribute : TaiNgheVN.Core.Validation.VnPhoneAttribute, IClientModelValidator
{
    public void AddValidation(ClientModelValidationContext context)
    {
        var error = FormatErrorMessage(context.ModelMetadata.GetDisplayName());
        context.Attributes.TryAdd("data-val", "true");
        context.Attributes.TryAdd("data-val-vnphone", error);
    }
}
