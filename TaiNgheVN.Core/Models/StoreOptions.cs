namespace TaiNgheVN.Core.Models;

/// <summary>
/// Cấu hình thông tin cửa hàng mặc định (bind từ appsettings.json mục "Store").
/// Dùng chung cho Footer, trang Giới thiệu, Chính sách đổi trả, Hóa đơn in và Seed dữ liệu.
/// </summary>
public class StoreOptions
{
    public const string SectionName = "Store";

    public string Name { get; set; } = "TaiNgheVN";
    public string Street { get; set; } = "31 Trịnh Đình Thảo";
    public string District { get; set; } = "Quận Tân Phú";
    public string Province { get; set; } = "Thành phố Hồ Chí Minh";
    public string FullAddress { get; set; } = "31 Trịnh Đình Thảo, Quận Tân Phú, TP. Hồ Chí Minh";
    public string Hotline { get; set; } = "1900 6789";
    public string Email { get; set; } = "support@tainghe.vn";
    public string Hours { get; set; } = "Thứ 2 – Thứ 7, 8:00 – 21:00";

    /// <summary>
    /// Thuế suất VAT (%) dùng để phân rã phần VAT đã bao gồm trong giá bán (giá hiển thị và
    /// snapshot đơn hàng đều là giá đã gồm VAT). Đặt 0 để ẩn dòng VAT trên hoá đơn in.
    /// Không cộng thêm VAT vào tổng thanh toán vì Order snapshot không có trường VAT riêng.
    /// </summary>
    public decimal VatRatePercent { get; set; } = 10m;
}
