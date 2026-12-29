using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Core.Entities;
using TaiNgheVN.Core.Models;
using TaiNgheVN.Core.Utilities;

namespace TaiNgheVN.Web.Services.Ai;

/// <summary>
/// Dựng tài liệu embedding cho sản phẩm và chính sách từ SSOT (StoreOptions, ReturnEligibility,
/// MembershipHelper, PaymentOptions, nội dung chính sách tĩnh). Không bao giờ đưa giá vào văn bản
/// hay payload của sản phẩm — giá được kiểm tra trực tiếp trên DB ở tầng retrieval/tool.
/// </summary>
public sealed class AiDocumentBuilder
{
    private const int MaxDescriptionCharacters = 8000;
    private const int MaxTechSpecsCharacters = 4000;
    private const int MaxPolicyChunkCharacters = 1100;

    private static readonly string[] PolicySlugArray =
    {
        "store-info",
        "return-policy",
        "shipping-policy",
        "payment",
        "membership",
        "faq",
        "privacy"
    };

    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new("\\s+", RegexOptions.Compiled);

    private readonly StoreOptions _store;
    private readonly PaymentOptions _payment;

    public AiDocumentBuilder(
        IOptions<StoreOptions>? storeOptions = null,
        IOptions<PaymentOptions>? paymentOptions = null)
    {
        _store = storeOptions?.Value ?? new StoreOptions();
        _payment = paymentOptions?.Value ?? new PaymentOptions();
    }

    public static IReadOnlyList<string> PolicySlugs { get; } = Array.AsReadOnly(PolicySlugArray);

    public sealed record PolicyChunkDocument(
        string Slug,
        string Title,
        int Index,
        string Text,
        string PointId,
        IReadOnlyDictionary<string, object?> Payload);

    public sealed record PolicyDocument(
        string Slug,
        string Title,
        IReadOnlyList<PolicyChunkDocument> Chunks);

    public sealed class ProductDocument
    {
        public int ProductId { get; init; }
        public string PointId { get; init; } = string.Empty;
        public string Text { get; init; } = string.Empty;
        public string ContentHash { get; init; } = string.Empty;
        public string MetadataHash { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public IReadOnlyDictionary<string, object?> Payload { get; init; } =
            new Dictionary<string, object?>();
    }

    public ProductDocument BuildProduct(Product product)
    {
        ArgumentNullException.ThrowIfNull(product);

        var name = ProductText(product.Name);
        var brand = ProductText(product.Brand);
        var categoryName = ProductText(product.Category?.Name);
        var description = CleanHtml(product.Description, MaxDescriptionCharacters);
        var techSpecs = FlattenTechSpecs(product.TechSpecsJson, MaxTechSpecsCharacters);
        var variantsText = BuildActiveVariantsText(product.Variants);

        var sb = new StringBuilder();
        if (name.Length > 0)
            sb.Append("Sản phẩm: ").Append(name);
        if (brand.Length > 0)
            AppendLine(sb, "Thương hiệu: " + brand);
        if (categoryName.Length > 0)
            AppendLine(sb, "Danh mục: " + categoryName);
        if (description.Length > 0)
            AppendLine(sb, "Mô tả: " + description);
        if (techSpecs.Length > 0)
            AppendLine(sb, "Thông số kỹ thuật: " + techSpecs);
        if (variantsText.Length > 0)
            AppendLine(sb, "Phiên bản: " + variantsText);

        var text = sb.ToString().Trim();
        var contentHash = ComputeSha256Hex(text);

        var canonicalMetadata = (product.IsActive ? "1" : "0")
            + "|"
            + (product.CategoryId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)
            + "|"
            + (product.Brand ?? string.Empty).Trim();
        var metadataHash = ComputeSha256Hex(canonicalMetadata);

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["entityType"] = "Product",
            ["entityId"] = product.Id.ToString(CultureInfo.InvariantCulture),
            ["docType"] = "product",
            ["visibility"] = "public",
            ["isActive"] = product.IsActive,
            ["categoryId"] = product.CategoryId,
            ["brand"] = product.Brand,
            ["name"] = product.Name,
            ["text"] = text
        };

        return new ProductDocument
        {
            ProductId = product.Id,
            PointId = VectorPointIds.ForProduct(product.Id),
            Text = text,
            ContentHash = contentHash,
            MetadataHash = metadataHash,
            IsActive = product.IsActive,
            Payload = payload
        };
    }

    public PolicyDocument BuildPolicy(string slug)
    {
        var requestedSlug = (slug ?? string.Empty).Trim();
        if (requestedSlug.Length == 0)
            return new PolicyDocument(string.Empty, string.Empty, Array.Empty<PolicyChunkDocument>());

        var canonicalSlug = PolicySlugArray.FirstOrDefault(
            s => string.Equals(s, requestedSlug, StringComparison.OrdinalIgnoreCase));
        if (canonicalSlug is null)
            return new PolicyDocument(requestedSlug, requestedSlug, Array.Empty<PolicyChunkDocument>());

        var title = GetPolicyTitle(canonicalSlug);
        var sections = BuildPolicySections(canonicalSlug);
        var chunkTexts = BuildChunks(sections, MaxPolicyChunkCharacters);
        var chunks = new List<PolicyChunkDocument>(chunkTexts.Count);

        for (var index = 0; index < chunkTexts.Count; index++)
        {
            var text = chunkTexts[index];
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["entityType"] = "Policy",
                ["entityId"] = canonicalSlug,
                ["docType"] = "policy",
                ["visibility"] = "public",
                ["slug"] = canonicalSlug,
                ["title"] = title,
                ["chunkIndex"] = index,
                ["text"] = text
            };

            chunks.Add(new PolicyChunkDocument(
                canonicalSlug,
                title,
                index,
                text,
                VectorPointIds.ForPolicyChunk(canonicalSlug, index),
                payload));
        }

        return new PolicyDocument(canonicalSlug, title, chunks);
    }

    public IReadOnlyList<PolicyDocument> BuildAllPolicies()
    {
        var result = new List<PolicyDocument>(PolicySlugArray.Length);
        foreach (var slug in PolicySlugArray)
            result.Add(BuildPolicy(slug));
        return result;
    }

    public static string ComputePolicyContentHash(PolicyDocument policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var joined = string.Join("\n", policy.Chunks.Select(c => c.Text ?? string.Empty));
        return ComputeSha256Hex(joined);
    }

    public static string ComputePolicyMetadataHash(PolicyDocument policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return ComputeSha256Hex($"{policy.Slug}|{policy.Title}");
    }

    public static string ComputeSha256Hex(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content ?? string.Empty);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private string GetStoreName() => CleanOrFallback(_store.Name, "TaiNgheVN");

    private string GetStoreAddress()
    {
        if (!string.IsNullOrWhiteSpace(_store.FullAddress))
            return _store.FullAddress.Trim();

        var parts = new[] { _store.Street, _store.District, _store.Province }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!.Trim())
            .ToArray();
        return parts.Length > 0
            ? string.Join(", ", parts)
            : "31 Trịnh Đình Thảo, Quận Tân Phú, TP. Hồ Chí Minh";
    }

    private string GetHotline() => CleanOrFallback(_store.Hotline, "1900 6789");

    private string GetEmail() => CleanOrFallback(_store.Email, "support@tainghe.vn");

    private string GetHours() => CleanOrFallback(_store.Hours, "Thứ 2 – Thứ 7, 8:00 – 21:00");

    private int GetPendingExpiryMinutes()
    {
        var ttl = _payment.GetPendingExpiryTtl();
        var minutes = (int)Math.Round(ttl.TotalMinutes, MidpointRounding.AwayFromZero);
        return minutes > 0 ? minutes : PaymentOptions.DefaultPendingExpiryMinutes;
    }

    private static string GetPolicyTitle(string canonicalSlug) => canonicalSlug switch
    {
        "store-info" => "Thông tin cửa hàng",
        "return-policy" => "Chính sách đổi trả",
        "shipping-policy" => "Chính sách vận chuyển",
        "payment" => "Chính sách thanh toán",
        "membership" => "Chương trình thành viên",
        "faq" => "Câu hỏi thường gặp",
        "privacy" => "Chính sách bảo mật",
        _ => canonicalSlug
    };

    private IReadOnlyList<string> BuildPolicySections(string canonicalSlug) => canonicalSlug switch
    {
        "store-info" => BuildStoreInfoSections(),
        "return-policy" => BuildReturnPolicySections(),
        "shipping-policy" => BuildShippingPolicySections(),
        "payment" => BuildPaymentSections(),
        "membership" => BuildMembershipSections(),
        "faq" => BuildFaqSections(),
        "privacy" => BuildPrivacySections(),
        _ => Array.Empty<string>()
    };

    private IReadOnlyList<string> BuildStoreInfoSections()
    {
        var storeName = GetStoreName();
        var address = GetStoreAddress();
        var hotline = GetHotline();
        var email = GetEmail();
        var hours = GetHours();
        var vatRate = _store.VatRatePercent;
        var vatText = vatRate > 0
            ? "Giá bán đã bao gồm thuế VAT " + vatRate.ToString("0.##", CultureInfo.InvariantCulture) + "%."
            : "Giá bán không bao gồm hoặc không áp dụng thuế VAT.";

        return new[]
        {
            $"Thông tin cửa hàng {storeName}",
            $"Tên cửa hàng: {storeName}. Địa chỉ: {address}. Hotline: {hotline}. Email: {email}. Giờ làm việc: {hours}.",
            $"{storeName} chuyên cung cấp tai nghe chính hãng 100%, nhập khẩu trực tiếp từ nhà sản xuất hoặc nhà phân phối ủy quyền. Mỗi sản phẩm đều có tem bảo hành và phiếu mua hàng.",
            $"{vatText} Chính sách đổi trả trong {ReturnEligibility.ReturnWindowDays} ngày kể từ ngày nhận hàng, giao hàng toàn quốc 63 tỉnh thành.",
            $"Cần hỗ trợ thêm, vui lòng liên hệ hotline {hotline} hoặc email {email} trong giờ làm việc ({hours})."
        };
    }

    private IReadOnlyList<string> BuildReturnPolicySections()
    {
        var days = ReturnEligibility.ReturnWindowDays;
        var hotline = GetHotline();
        var email = GetEmail();
        var address = GetStoreAddress();

        return new[]
        {
            $"Chính sách đổi trả của {GetStoreName()}: đổi trả miễn phí trong {days} ngày kể từ ngày nhận hàng.",
            "Điều kiện đổi trả: sản phẩm bị lỗi kỹ thuật từ nhà sản xuất; sản phẩm không đúng mô tả trên website; sản phẩm bị hư hỏng trong quá trình vận chuyển; sản phẩm còn nguyên tem, seal, phụ kiện và hộp đựng.",
            $"Quy trình đổi trả: bước 1, liên hệ hotline {hotline} hoặc email {email}; bước 2, cung cấp mã đơn hàng và lý do đổi trả; bước 3, gửi sản phẩm về địa chỉ {address}; bước 4, kiểm tra và xử lý trong 1–3 ngày làm việc; bước 5, hoàn tiền hoặc đổi sản phẩm mới.",
            "Hoàn tiền: sau khi kiểm tra sản phẩm đủ điều kiện đổi trả, chúng tôi hoàn tiền trong 3–5 ngày làm việc qua phương thức thanh toán ban đầu.",
            $"Trường hợp không được đổi trả: sản phẩm đã qua sử dụng hoặc có dấu hiệu hư hỏng do người dùng; quá thời hạn {days} ngày kể từ ngày nhận hàng; không còn đầy đủ phụ kiện, hộp đựng.",
            $"Cần hỗ trợ thêm về đổi trả? Gọi hotline {hotline} hoặc email {email}."
        };
    }

    private IReadOnlyList<string> BuildShippingPolicySections()
    {
        var days = ReturnEligibility.ReturnWindowDays;
        var hotline = GetHotline();
        var bronzeThreshold = FormatNumber(MembershipHelper.BronzeFreeShippingThreshold);
        var silverThreshold = FormatNumber(MembershipHelper.SilverFreeShippingThreshold);

        return new[]
        {
            $"Chính sách vận chuyển của {GetStoreName()}: giao nhanh, đóng gói cẩn thận, giao hàng toàn quốc 63 tỉnh thành.",
            $"Phạm vi và phí giao hàng: giao hàng toàn quốc 63 tỉnh thành. Phí vận chuyển tính theo khu vực, dao động 20.000₫–35.000₫. Miễn phí vận chuyển cho đơn hàng từ {bronzeThreshold}₫ (hạng Đồng), từ {silverThreshold}₫ (hạng Bạc) và miễn phí mọi đơn cho hạng Vàng. Đơn hàng dưới mức miễn phí được tính phí theo biểu phí của đơn vị vận chuyển.",
            "Thời gian giao hàng: nội thành TP.HCM và Hà Nội giao nhanh 2–4 giờ; ngoại thành TP.HCM và Hà Nội 1 ngày; các tỉnh lân cận 1–2 ngày; các tỉnh xa 2–3 ngày.",
            "Đối tác vận chuyển: GHN, GHTK, Viettel Post và J&T Express.",
            $"Kiểm tra trước khi nhận: quý khách được quyền kiểm tra sản phẩm trước khi thanh toán với đơn COD. Nếu sản phẩm bị hư hỏng hoặc sai, vui lòng từ chối nhận hàng và liên hệ ngay hotline {hotline}.",
            $"Đổi trả và bảo hành: sản phẩm được đổi trả trong {days} ngày kể từ ngày nhận hàng nếu còn đầy đủ hộp và phụ kiện."
        };
    }

    private IReadOnlyList<string> BuildPaymentSections()
    {
        var ttlMinutes = GetPendingExpiryMinutes();
        var hotline = GetHotline();

        return new[]
        {
            $"Chính sách thanh toán của {GetStoreName()}: hỗ trợ thanh toán khi nhận hàng (COD) và chuyển khoản ngân hàng qua mã VietQR. Các phương thức thanh toán khác sẽ được cập nhật sớm.",
            $"Thanh toán khi nhận hàng (COD): khách hàng thanh toán tiền mặt khi nhận hàng và được kiểm tra sản phẩm trước khi thanh toán. Đơn COD không có thời hạn thanh toán trực tuyến.",
            $"Chuyển khoản ngân hàng (VietQR): đơn hàng ở trạng thái Pending và cần được thanh toán trong vòng {ttlMinutes} phút kể từ khi đặt hàng. Quá {ttlMinutes} phút chưa thanh toán, đơn hàng Pending sẽ tự động bị hủy và tồn kho được giải phóng. Khi chuyển khoản, vui lòng ghi mã đơn hàng trong nội dung chuyển khoản để hệ thống đối soát.",
            $"Sau khi thanh toán chuyển khoản được đối soát, đơn hàng sẽ được xác nhận và xử lý. Cần hỗ trợ thanh toán, vui lòng liên hệ hotline {hotline}."
        };
    }

    private IReadOnlyList<string> BuildMembershipSections()
    {
        var bronzeMax = FormatNumber(MembershipHelper.SilverPointsThreshold - 1);
        var silverMin = FormatNumber(MembershipHelper.SilverPointsThreshold);
        var silverMax = FormatNumber(MembershipHelper.GoldPointsThreshold - 1);
        var goldMin = FormatNumber(MembershipHelper.GoldPointsThreshold);
        var silverCap = FormatNumber(MembershipHelper.SilverMaxDiscountCap);
        var goldCap = FormatNumber(MembershipHelper.GoldMaxDiscountCap);
        var bronzeFreeShip = FormatNumber(MembershipHelper.BronzeFreeShippingThreshold);
        var silverFreeShip = FormatNumber(MembershipHelper.SilverFreeShippingThreshold);

        return new[]
        {
            $"Chương trình thành viên {GetStoreName()}: tích điểm 1 điểm cho mỗi 10.000₫ trong đơn hàng.",
            $"Hạng Đồng (Bronze): 0–{bronzeMax} điểm, giảm 0% và miễn phí vận chuyển cho đơn từ {bronzeFreeShip}₫.",
            $"Hạng Bạc (Silver): {silverMin}–{silverMax} điểm, giảm {MembershipHelper.SilverDiscountPercent}% tối đa {silverCap}₫ mỗi đơn và miễn phí vận chuyển cho đơn từ {silverFreeShip}₫.",
            $"Hạng Vàng (Gold): từ {goldMin} điểm, giảm {MembershipHelper.GoldDiscountPercent}% tối đa {goldCap}₫ mỗi đơn, miễn phí vận chuyển mọi đơn và ưu tiên bảo hành.",
            $"Ưu đãi thành viên và mã giảm giá (coupon) được áp dụng đồng thời trên cùng đơn hàng. Trần giảm giá thành viên tối đa là {silverCap}₫ cho hạng Bạc và {goldCap}₫ cho hạng Vàng."
        };
    }

    private IReadOnlyList<string> BuildFaqSections()
    {
        var storeName = GetStoreName();
        var days = ReturnEligibility.ReturnWindowDays;
        var email = GetEmail();
        var hotline = GetHotline();
        var hours = GetHours();
        var ttlMinutes = GetPendingExpiryMinutes();

        var bronzeMax = FormatNumber(MembershipHelper.SilverPointsThreshold - 1);
        var silverMin = FormatNumber(MembershipHelper.SilverPointsThreshold);
        var silverMax = FormatNumber(MembershipHelper.GoldPointsThreshold - 1);
        var goldMin = FormatNumber(MembershipHelper.GoldPointsThreshold);
        var silverCap = FormatNumber(MembershipHelper.SilverMaxDiscountCap);
        var goldCap = FormatNumber(MembershipHelper.GoldMaxDiscountCap);
        var bronzeFreeShip = FormatNumber(MembershipHelper.BronzeFreeShippingThreshold);
        var silverFreeShip = FormatNumber(MembershipHelper.SilverFreeShippingThreshold);

        return new[]
        {
            $"Hỏi: Sản phẩm có chính hãng không? Đáp: Tất cả sản phẩm tại {storeName} đều là hàng chính hãng 100%, nhập khẩu trực tiếp từ nhà sản xuất hoặc nhà phân phối ủy quyền. Mỗi sản phẩm đều có tem bảo hành và phiếu mua hàng.",
            $"Hỏi: Tôi có thể đổi trả sản phẩm không? Đáp: Bạn có thể đổi trả trong vòng {days} ngày kể từ ngày nhận hàng. Sản phẩm phải còn nguyên vẹn, đầy đủ phụ kiện và hộp. Chúng tôi sẽ hoàn tiền 100% nếu sản phẩm bị lỗi.",
            $"Hỏi: Phí vận chuyển là bao nhiêu? Đáp: Phí vận chuyển tính theo khu vực (20.000₫–35.000₫). Miễn phí vận chuyển cho đơn từ {bronzeFreeShip}₫ (hạng Đồng), từ {silverFreeShip}₫ (hạng Bạc) và miễn phí mọi đơn cho hạng Vàng.",
            $"Hỏi: Làm sao để tích điểm thành viên? Đáp: Mỗi 10.000₫ trong đơn hàng được 1 điểm. Hạng Đồng (0–{bronzeMax} điểm): giảm 0%, miễn phí vận chuyển từ {bronzeFreeShip}₫; hạng Bạc ({silverMin}–{silverMax} điểm): giảm {MembershipHelper.SilverDiscountPercent}% tối đa {silverCap}₫, miễn phí vận chuyển từ {silverFreeShip}₫; hạng Vàng (từ {goldMin} điểm): giảm {MembershipHelper.GoldDiscountPercent}% tối đa {goldCap}₫, miễn phí vận chuyển mọi đơn và ưu tiên bảo hành.",
            $"Hỏi: Có thể kết hợp mã giảm giá với ưu đãi thành viên không? Đáp: Có. Ưu đãi thành viên (tối đa {silverCap}₫ hạng Bạc / {goldCap}₫ hạng Vàng) và mã giảm giá (coupon) được áp dụng đồng thời trên cùng đơn hàng.",
            $"Hỏi: Tôi quên mật khẩu thì làm sao? Đáp: Bạn có thể liên hệ {email} hoặc hotline {hotline} để được hỗ trợ đặt lại mật khẩu.",
            $"Hỏi: Phương thức thanh toán nào được chấp nhận? Đáp: Chúng tôi hỗ trợ thanh toán khi nhận hàng (COD) và chuyển khoản ngân hàng (VietQR). Đơn chuyển khoản trực tuyến ở trạng thái Pending cần thanh toán trong {ttlMinutes} phút, quá hạn sẽ tự động hủy. Các phương thức khác sẽ được cập nhật sớm.",
            $"Không tìm thấy câu trả lời? Liên hệ {email} hoặc hotline {hotline} — {hours}."
        };
    }

    private IReadOnlyList<string> BuildPrivacySections()
    {
        var storeName = GetStoreName();
        var email = GetEmail();
        var hotline = GetHotline();

        return new[]
        {
            $"Chính sách bảo mật của {storeName}: cam kết bảo vệ quyền riêng tư của khách hàng. Mọi thông tin cá nhân được thu thập chỉ được sử dụng cho mục đích xử lý đơn hàng, chăm sóc khách hàng và cải thiện dịch vụ. Chúng tôi không chia sẻ thông tin khách hàng cho bên thứ ba khi chưa có sự đồng ý.",
            "Thông tin chúng tôi thu thập: họ tên, số điện thoại và địa chỉ giao hàng; địa chỉ email dùng cho đăng nhập và nhận thông báo đơn hàng; lịch sử mua hàng, sản phẩm yêu thích và điểm thành viên; thông tin kỹ thuật của phiên truy cập như trình duyệt và thiết bị.",
            "Mục đích sử dụng: xác nhận đơn hàng, giao hàng, xử lý đổi trả và bảo hành; gửi thông báo về ưu đãi nếu bạn đăng ký nhận tin. Chúng tôi không bán hoặc cho thuê dữ liệu khách hàng.",
            "Bảo mật dữ liệu: dữ liệu được lưu trữ trên hệ thống có kiểm soát truy cập và mã hóa khi truyền tải. Chỉ nhân sự cần thiết cho việc xử lý đơn hàng mới có quyền truy cập thông tin cá nhân.",
            $"Quyền của bạn: bạn có thể yêu cầu xem, chỉnh sửa hoặc xóa thông tin cá nhân bằng cách liên hệ email {email} hoặc hotline {hotline}."
        };
    }

    private static string ProductText(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : WhitespaceRegex.Replace(value, " ").Trim();

    private static string CleanHtml(string? html, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var decoded = WebUtility.HtmlDecode(html) ?? string.Empty;
        var withoutTags = HtmlTagRegex.Replace(decoded, " ");
        var collapsed = WhitespaceRegex.Replace(withoutTags, " ").Trim();
        if (collapsed.Length > maxChars)
            collapsed = collapsed[..maxChars].TrimEnd();
        return collapsed;
    }

    private static string FlattenTechSpecs(string? techSpecsJson, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(techSpecsJson))
            return string.Empty;

        var raw = techSpecsJson.Trim();
        string flattened;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            flattened = FlattenJsonElement(doc.RootElement);
        }
        catch (JsonException)
        {
            flattened = raw;
        }

        flattened = WhitespaceRegex.Replace(flattened, " ").Trim();
        if (flattened.Length > maxChars)
            flattened = flattened[..maxChars].TrimEnd();
        return flattened;
    }

    private static string FlattenJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var parts = new List<string>();
                foreach (var property in element.EnumerateObject())
                {
                    var value = FlattenJsonElement(property.Value);
                    if (value.Length == 0) continue;
                    parts.Add($"{property.Name.Trim()}: {value}");
                }
                return string.Join("; ", parts);
            }
            case JsonValueKind.Array:
            {
                var parts = new List<string>();
                foreach (var item in element.EnumerateArray())
                {
                    var value = FlattenJsonElement(item);
                    if (value.Length > 0) parts.Add(value);
                }
                return string.Join(", ", parts);
            }
            case JsonValueKind.String:
                return element.GetString()?.Trim() ?? string.Empty;
            case JsonValueKind.Number:
                return element.GetRawText();
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            default:
                return string.Empty;
        }
    }

    private static string BuildActiveVariantsText(ICollection<ProductVariant>? variants)
    {
        if (variants is null || variants.Count == 0)
            return string.Empty;

        var active = variants
            .Where(v => v is not null && v.IsActive)
            .OrderBy(v => v.SKU ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(v => v.Color ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(v => v.OptionName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(v => v.Id)
            .Select(v =>
            {
                var parts = new[] { v.Color, v.OptionName, v.SKU }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => WhitespaceRegex.Replace(p, " ").Trim())
                    .Where(p => p.Length > 0)
                    .ToArray();
                return string.Join(" / ", parts);
            })
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return string.Join("; ", active);
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(line);
    }

    private static string CleanOrFallback(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string FormatNumber(long value)
        => value.ToString("N0", CultureInfo.InvariantCulture).Replace(',', '.');

    private static List<string> BuildChunks(IEnumerable<string> sections, int maxChars)
    {
        var segments = new List<string>();
        foreach (var section in sections)
        {
            var normalized = NormalizeBlock(section);
            if (normalized.Length == 0) continue;
            foreach (var piece in SplitLongText(normalized, maxChars))
            {
                var trimmed = piece.Trim();
                if (trimmed.Length > 0) segments.Add(trimmed);
            }
        }

        var chunks = new List<string>();
        var current = new StringBuilder();

        foreach (var segment in segments)
        {
            if (current.Length == 0)
            {
                current.Append(segment);
            }
            else if (current.Length + 2 + segment.Length <= maxChars)
            {
                current.Append("\n\n").Append(segment);
            }
            else
            {
                var chunk = current.ToString().Trim();
                if (chunk.Length > 0) chunks.Add(chunk);
                current.Clear();
                current.Append(segment);
            }
        }

        if (current.Length > 0)
        {
            var last = current.ToString().Trim();
            if (last.Length > 0) chunks.Add(last);
        }

        return chunks;
    }

    private static string NormalizeBlock(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return WhitespaceRegex.Replace(normalized, match =>
        {
            var value = match.Value;
            return value.Contains('\n') ? "\n\n" : " ";
        });
    }

    private static IEnumerable<string> SplitLongText(string text, int maxChars)
    {
        var remaining = text;
        while (remaining.Length > maxChars)
        {
            var window = remaining[..maxChars];
            var splitAt = FindSplitIndex(window, maxChars);
            var piece = remaining[..splitAt].Trim();
            if (piece.Length > 0) yield return piece;
            remaining = remaining[splitAt..].TrimStart();
        }

        if (remaining.Trim().Length > 0)
            yield return remaining.Trim();
    }

    private static int FindSplitIndex(string window, int maxChars)
    {
        var minIndex = maxChars / 2;

        var newlineIndex = window.LastIndexOf('\n');
        if (newlineIndex >= minIndex)
            return newlineIndex + 1;

        for (var i = window.Length - 1; i >= minIndex; i--)
        {
            var c = window[i];
            if (c is '.' or '!' or '?' or ';'
                && (i == window.Length - 1 || char.IsWhiteSpace(window[i + 1])))
            {
                return i + 1;
            }
        }

        var spaceIndex = window.LastIndexOf(' ');
        if (spaceIndex >= minIndex)
            return spaceIndex + 1;

        return maxChars;
    }
}
