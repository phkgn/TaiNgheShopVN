using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Mở rộng catalog: ~100 sản phẩm đa dạng (Over-ear, TWS, IEM có dây, Gaming, Sport, DAC/AMP, DAP, Phụ kiện).
/// Chạy idempotent lúc startup (kiểm tra theo Name), không cần migration mới.
/// Giá tham khảo thị trường VN 2025-2026 (Sony XM6 ~9.99M, Chu 2 ~550k, Aria 2 ~2.29M...).
/// </summary>
public static class ExtendedCatalogSeed
{
    public static List<Category> ExtraCategories => new()
    {
        new Category { Id = 5, Name = "IEM Có dây", Description = "Tai nghe in-ear có dây Hi-Fi cho audiophile, dễ nâng cấp dây.", SortOrder = 5 },
        new Category { Id = 6, Name = "DAC & AMP", Description = "DAC/AMP để bàn và di động: dongle, Bluetooth, giải mã Hi-Res.", SortOrder = 6 },
        new Category { Id = 7, Name = "Máy nghe nhạc", Description = "Máy nghe nhạc lossless (DAP) cho audiophile di động.", SortOrder = 7 },
        new Category { Id = 8, Name = "Phụ kiện", Description = "Eartip, foam, pad thay thế, hộp đựng, dây nâng cấp, giá treo.", SortOrder = 8 },
    };

    public sealed class SeedVariant
    {
        public string Color { get; set; } = "";
        public string Option { get; set; } = "";
        public long? Price { get; set; }
        public int Stock { get; set; }
        public string Sku { get; set; } = "";
        public SeedVariant() {}
        public SeedVariant(string color, string option, long? price, int stock, string sku)
        { Color = color; Option = option; Price = price; Stock = stock; Sku = sku; }
        public void Deconstruct(out string color, out string option, out long? price, out int stock, out string sku)
        { color = Color; option = Option; price = Price; stock = Stock; sku = Sku; }
    }
    public sealed class SeedItem
    {
        public Product Product { get; set; } = new();
        public List<SeedVariant> Variants { get; set; } = new();
        public void Deconstruct(out Product product, out List<SeedVariant> variants)
        { product = Product; variants = Variants; }
    }

    // Dựng entity variant từ dữ liệu seed để startup seeding và test dùng chung một logic.
    // Variant không có giá riêng phải là "base" để theo giá sale của Product; chỉ variant
    // có giá riêng tường minh mới là "fixed" (không hưởng sale).
    public static ProductVariant CreateVariant(Product product, SeedVariant variant, string sku)
    {
        return new ProductVariant
        {
            ProductId = product.Id,
            Color = variant.Color,
            OptionName = variant.Option,
            PriceType = variant.Price.HasValue ? "fixed" : "base",
            Price = variant.Price ?? product.Price,
            ExtraPrice = 0,
            Stock = variant.Stock,
            SKU = sku
        };
    }

    // Phát hiện dữ liệu seed cũ đã tạo variant "fixed" bằng đúng giá gốc cho sản phẩm có SalePrice
    // (fingerprint: toàn bộ variant fixed và Price == Product.Price). Dùng để nâng cấp idempotent
    // các DB đã seed trước bản sửa mà không đụng tới variant admin đã tùy chỉnh.
    public static bool HasLegacyFixedSaleVariants(Product product, IEnumerable<ProductVariant> variants)
    {
        if (!product.SalePrice.HasValue || product.SalePrice.Value >= product.Price)
            return false;
        var list = variants as IReadOnlyCollection<ProductVariant> ?? variants.ToList();
        return list.Count > 0
            && list.All(v => v.PriceType == "fixed" && v.Price == product.Price);
    }

    // (Name, Brand, Price, SalePrice, SaleEnd, CategoryId, Stock, Specs, Desc)
    public static List<SeedItem> Catalog => new()
    {
        // ---------- OVER-EAR (Cat 1) ----------
        new SeedItem { Product = new Product {
                Name = "Sony WH-1000XM6", Brand = "Sony", Price = 10_390_000, SalePrice = 9_990_000,
                SaleEndDate = new DateTime(2027, 1, 31), Stock = 22, CategoryId = 1,
                Description = "Flagship chống ồn mới nhất của Sony với chip QN3 + 12 mic, âm trường rộng, hỗ trợ LDAC/LE Audio, pin 30 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 30mm carbon","Impedance":"48 Ohm","Sensitivity":"102dB","Frequency":"4Hz - 40kHz","Connection":"Bluetooth 5.3 / LDAC / 3.5mm","ANC":"Có (QN3, 12 mic)","Battery":"30 giờ (ANC bật)","Weight":"254g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 14, "SONY-XM6-BLK"), new SeedVariant("Bạc", "Mặc định", null, 8, "SONY-XM6-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Sennheiser Momentum 4 Wireless", Brand = "Sennheiser", Price = 9_490_000, SalePrice = 8_490_000,
                SaleEndDate = new DateTime(2027, 2, 28), Stock = 18, CategoryId = 1,
                Description = "Chất âm Sennheiser đặc trưng, chi tiết, pin khủng 60 giờ, ANC thích ứng, đệm tai sâu đeo lâu không mỏi.",
                TechSpecsJson = """{"Driver":"Dynamic 42mm","Impedance":"470 Ohm (passive)","Frequency":"6Hz - 22kHz","Connection":"Bluetooth 5.2 / aptX Adaptive","ANC":"Có (Adaptive)","Battery":"60 giờ","Weight":"293g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "SEN-M4-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "SEN-M4-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Bose QuietComfort Ultra Gen 2", Brand = "Bose", Price = 11_490_000, Stock = 12, CategoryId = 1,
                Description = "Chống ồn đầu bảng với CustomTune + Immersive Audio không gian, đàm thoại rõ trong môi trường ồn.",
                TechSpecsJson = """{"Driver":"TriPort 35mm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.4 / aptX Adaptive","ANC":"Có (CustomTune + Immersive)","Battery":"30 giờ","Weight":"252g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 7, "BOSE-QCU2-BLK"), new SeedVariant("Trắng khói", "Mặc định", null, 5, "BOSE-QCU2-SMK") }
        },
        new SeedItem { Product = new Product {
                Name = "Marshall Monitor III ANC", Brand = "Marshall", Price = 8_290_000, Stock = 15, CategoryId = 1,
                Description = "Phong cách rock cổ điển, âm ấm, bass dày, pin 70 giờ (ANC bật), gập gọn mang đi tour.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Impedance":"32 Ohm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.4 / 3.5mm","ANC":"Có","Battery":"70 giờ","Weight":"250g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "MAR-MON3-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Live 770NC", Brand = "JBL", Price = 3_990_000, SalePrice = 3_290_000,
                SaleEndDate = new DateTime(2027, 3, 31), Stock = 30, CategoryId = 1,
                Description = "Tai nghe quốc dân: JBL Signature Sound, ANC thích ứng, đa điểm, pin 65 giờ, giá dễ tiếp cận.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Impedance":"32 Ohm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3 / đa điểm","ANC":"Có (Adaptive)","Battery":"65 giờ","Weight":"256g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 18, "JBL-770-BLK"), new SeedVariant("Xanh", "Mặc định", null, 12, "JBL-770-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Audio-Technica ATH-M50xBT2", Brand = "Audio-Technica", Price = 4_990_000, Stock = 20, CategoryId = 1,
                Description = "Huyền thoại kiểm âm bản Bluetooth: âm phẳng, chi tiết, hợp nghe tạp, làm nhạc, pin 50 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 45mm","Impedance":"38 Ohm","Sensitivity":"99dB","Frequency":"15Hz - 28kHz","Connection":"Bluetooth 5.0 / aptX / 3.5mm","ANC":"Không","Battery":"50 giờ","Weight":"307g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "ATH-M50BT2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Sony ULT Wear", Brand = "Sony", Price = 5_490_000, SalePrice = 4_790_000,
                SaleEndDate = new DateTime(2027, 1, 15), Stock = 25, CategoryId = 1,
                Description = "Dòng bass-head ULT Power Sound, nút ULT tăng bass, ANC tốt, pin 30-50 giờ, hợp EDM/hip-hop.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.2 / LDAC","ANC":"Có","Battery":"30 giờ (ANC) / 50 giờ","Weight":"255g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "SONY-ULT-BLK"), new SeedVariant("Xám", "Mặc định", null, 10, "SONY-ULT-GRY") }
        },
        new SeedItem { Product = new Product {
                Name = "Apple AirPods Max USB-C", Brand = "Apple", Price = 13_990_000, Stock = 10, CategoryId = 1,
                Description = "Over-ear cao cấp nhất của Apple: chip H1, Spatial Audio + head tracking, núm Digital Crown, đệm knit-mesh.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm Apple","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.0 / USB-C Lossless","ANC":"Có (8 mic)","Battery":"20 giờ","Weight":"384g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Xanh", "Mặc định", null, 4, "APP-MAX-BLU"), new SeedVariant("Tím", "Mặc định", null, 3, "APP-MAX-PRP"), new SeedVariant("Cam", "Mặc định", null, 3, "APP-MAX-ORG") }
        },

        // ---------- TWS (Cat 2) ----------
        new SeedItem { Product = new Product {
                Name = "Sony WF-1000XM5", Brand = "Sony", Price = 6_590_000, SalePrice = 4_990_000,
                SaleEndDate = new DateTime(2027, 2, 15), Stock = 35, CategoryId = 2,
                Description = "TWS flagship nhỏ gọn: 2 chip + 3 mic mỗi bên, chống ồn tốt nhất phân khúc, LDAC, pin 8+16 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic X 8.4mm","Frequency":"20Hz - 40kHz","Connection":"Bluetooth 5.3 / LDAC","ANC":"Có (2 chip)","Battery":"8 giờ (24 giờ với case)","Weight":"5.9g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "SONY-WF5-BLK"), new SeedVariant("Bạc", "Mặc định", null, 15, "SONY-WF5-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Technics EAH-AZ100", Brand = "Technics", Price = 6_990_000, Stock = 14, CategoryId = 2,
                Description = "TWS audiophile của Technics: driver từ tính kép, LDAC, 3 mic MEMS, âm cân bằng, hợp jazz/acoustic.",
                TechSpecsJson = """{"Driver":"Magnetic Fluid 10mm","Frequency":"20Hz - 40kHz","Connection":"Bluetooth 5.3 / LDAC / đa điểm","ANC":"Có (Dual-hybrid)","Battery":"10 giờ (28 giờ với case)","Weight":"5.9g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "TEC-AZ100-BLK"), new SeedVariant("Bạc", "Mặc định", null, 6, "TEC-AZ100-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Bose QuietComfort Earbuds II", Brand = "Bose", Price = 6_490_000, SalePrice = 5_490_000,
                SaleEndDate = new DateTime(2027, 1, 20), Stock = 16, CategoryId = 2,
                Description = "Chống ồn TWS mạnh mẽ, vừa tai nhiều cỡ, âm Bose ấm, xuyên âm tự nhiên.",
                TechSpecsJson = """{"Driver":"Dynamic 9mm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Có (CustomTune)","Battery":"6 giờ (24 giờ với case)","Weight":"6.2g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 9, "BOSE-QCE2-BLK"), new SeedVariant("Trắng", "Mặc định", null, 7, "BOSE-QCE2-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Samsung Galaxy Buds3 Pro", Brand = "Samsung", Price = 4_990_000, Stock = 28, CategoryId = 2,
                Description = "TWS cao cấp cho hệ Galaxy: 2 driver, ANC thích ứng, dịch trực tiếp Galaxy AI, âm giàu chi tiết.",
                TechSpecsJson = """{"Driver":"Dual (10.5mm + 6.1mm planar)","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.4 / SSC","ANC":"Có (Adaptive)","Battery":"6 giờ (26 giờ với case)","Weight":"5.4g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 16, "SAM-B3P-SLV"), new SeedVariant("Trắng", "Mặc định", null, 12, "SAM-B3P-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Soundcore Liberty 4 Pro", Brand = "Anker", Price = 3_290_000, SalePrice = 2_490_000,
                SaleEndDate = new DateTime(2027, 3, 15), Stock = 40, CategoryId = 2,
                Description = "TWS ngon-bổ-rẻ: 2 driver ACAA, LDAC, 6 mic AI, màn hình cảm ứng trên case, pin sạc 5 phút dùng 4 giờ.",
                TechSpecsJson = """{"Driver":"Dual ACAA 10.5mm + tweeter","Frequency":"20Hz - 40kHz","Connection":"Bluetooth 5.3 / LDAC","ANC":"Có (Adaptive 2.0)","Battery":"10 giờ (40 giờ với case)","Weight":"5.0g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 22, "ANK-L4P-BLK"), new SeedVariant("Xanh", "Mặc định", null, 18, "ANK-L4P-GRN") }
        },
        new SeedItem { Product = new Product {
                Name = "EarFun Air Pro 4", Brand = "EarFun", Price = 2_190_000, SalePrice = 1_890_000,
                SaleEndDate = new DateTime(2027, 2, 28), Stock = 45, CategoryId = 2,
                Description = "Best-budget 2025: chip QCC3091, aptX Lossless, ANC -52dB, 6 mic, pin 11+41 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 11mm + Knowles BA","Frequency":"20Hz - 40kHz","Connection":"Bluetooth 5.4 / aptX Lossless","ANC":"Có (-52dB)","Battery":"11 giờ (52 giờ với case)","Weight":"5.1g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 25, "EAR-AP4-BLK"), new SeedVariant("Trắng", "Mặc định", null, 20, "EAR-AP4-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Live Beam 3", Brand = "JBL", Price = 3_490_000, Stock = 26, CategoryId = 2,
                Description = "TWS có màn hình LED trên case, JBL Spatial Sound, ANC True Adaptive, chuẩn IP55 đi mưa.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3 / đa điểm","ANC":"Có (True Adaptive)","Battery":"12 giờ (48 giờ với case)","Weight":"5.0g mỗi bên","Type":"In-ear (TWS)","WaterResistance":"IP55"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "JBL-BEAM3-BLK"), new SeedVariant("Bạc", "Mặc định", null, 11, "JBL-BEAM3-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Nothing Ear (a)", Brand = "Nothing", Price = 2_490_000, SalePrice = 2_190_000,
                SaleEndDate = new DateTime(2027, 1, 31), Stock = 32, CategoryId = 2,
                Description = "Thiết kế trong suốt độc lạ, driver 11mm, LDAC, ANC -45dB, pin 42 giờ, hợp giới trẻ.",
                TechSpecsJson = """{"Driver":"Dynamic 11mm","Frequency":"20Hz - 40kHz","Connection":"Bluetooth 5.3 / LDAC","ANC":"Có (-45dB)","Battery":"9.5 giờ (42 giờ với case)","Weight":"4.8g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Mặc định", null, 18, "NOT-EARA-WHT"), new SeedVariant("Đen", "Mặc định", null, 14, "NOT-EARA-BLK") }
        },

        // ---------- IEM CÓ DÂY (Cat 5) ----------
        new SeedItem { Product = new Product {
                Name = "Moondrop Aria 2", Brand = "Moondrop", Price = 2_290_000, Stock = 30, CategoryId = 5,
                Description = "Chuẩn vàng IEM ~$89: 1DD mạ, âm V-shape cân bằng, vocal ngọt, dây thay được 0.78mm.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm LCP","Impedance":"33 Ohm","Sensitivity":"121dB","Frequency":"5Hz - 40kHz","Connection":"0.78mm 2-pin / 3.5mm","ANC":"Không","Weight":"7g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 30, "MOO-ARIA2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Moondrop Chu 2", Brand = "Moondrop", Price = 550_000, Stock = 80, CategoryId = 5,
                Description = "Best-choice dưới 600k: âm cân bằng vượt tầm giá, mic tốt, hợp nghe tạp và gaming mobile.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Impedance":"18 Ohm","Sensitivity":"120dB","Frequency":"10Hz - 35kHz","Connection":"0.78mm / 3.5mm + Mic","ANC":"Không","Weight":"4.5g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Có Mic", null, 45, "MOO-CHU2-MIC"), new SeedVariant("Bạc", "Không Mic", null, 35, "MOO-CHU2-NOMIC") }
        },
        new SeedItem { Product = new Product {
                Name = "Truthear Hexa", Brand = "Truthear", Price = 1_990_000, Stock = 25, CategoryId = 5,
                Description = "1DD + 3BA, âm neutral-airy, treble mượt, hợp vocal/jazz/acoustic, phối ghép điện thoại tốt.",
                TechSpecsJson = """{"Driver":"1DD + 3BA","Impedance":"19.5 Ohm","Sensitivity":"120dB","Frequency":"8Hz - 40kHz","Connection":"0.78mm / 3.5mm","ANC":"Không","Weight":"6g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Trong suốt", "Mặc định", null, 25, "TRU-HEXA-CLR") }
        },
        new SeedItem { Product = new Product {
                Name = "Simgot EW200", Brand = "Simgot", Price = 790_000, Stock = 50, CategoryId = 5,
                Description = "IEM kỹ thuật nhất dưới 1 triệu: driver ceramic 10mm, âm sáng chi tiết, hợp nghe nhạc cụ.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm Ceramic","Impedance":"28 Ohm","Sensitivity":"122dB","Frequency":"15Hz - 40kHz","Connection":"0.78mm / 3.5mm","ANC":"Không","Weight":"6g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 50, "SIM-EW200-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "7Hz Sonus", Brand = "7Hz", Price = 1_490_000, Stock = 28, CategoryId = 5,
                Description = "1DD + 1BA, housing resin đẹp, âm cân bằng hơi ấm, bass gọn, vocal dày.",
                TechSpecsJson = """{"Driver":"1DD + 1BA","Impedance":"15 Ohm","Sensitivity":"109dB","Frequency":"10Hz - 40kHz","Connection":"MMCX / 3.5mm","ANC":"Không","Weight":"7g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Xanh", "Mặc định", null, 28, "7HZ-SONUS-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio FH3", Brand = "Fiio", Price = 2_690_000, Stock = 18, CategoryId = 5,
                Description = "Huyền thoại 1DD beryllium + 2BA Knowles: bass sâu, treble tơi, dây đồng đơn tinh thể thay được.",
                TechSpecsJson = """{"Driver":"1DD Beryllium + 2BA","Impedance":"24 Ohm","Sensitivity":"114dB","Frequency":"10Hz - 40kHz","Connection":"MMCX / 2.5/3.5/4.4mm","ANC":"Không","Weight":"7.5g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 18, "FIO-FH3-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Tangzu Wan'er S.G", Brand = "Tangzu", Price = 590_000, Stock = 70, CategoryId = 5,
                Description = "Nữ hoàng phân khúc 500k: âm ấm mượt, vocal lùi nhẹ, đeo thoải mái, màu sắc trẻ trung.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm PET","Impedance":"20 Ohm","Sensitivity":"107dB","Frequency":"20Hz - 20kHz","Connection":"0.78mm / 3.5mm + Mic","ANC":"Không","Weight":"4g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Có Mic", null, 40, "TAN-WANER-MIC"), new SeedVariant("Đen", "Không Mic", null, 30, "TAN-WANER-NOMIC") }
        },
        new SeedItem { Product = new Product {
                Name = "KZ ZAX", Brand = "KZ", Price = 890_000, SalePrice = 790_000,
                SaleEndDate = new DateTime(2027, 4, 30), Stock = 60, CategoryId = 5,
                Description = "1DD + 7BA mỗi bên: âm V-shape sôi động, hợp EDM/pop/game, dây bạc nâng cấp được.",
                TechSpecsJson = """{"Driver":"1DD + 7BA","Impedance":"24 Ohm","Sensitivity":"113dB","Frequency":"10Hz - 40kHz","Connection":"0.78mm / 3.5mm","ANC":"Không","Weight":"6g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Có Mic", null, 35, "KZ-ZAX-MIC"), new SeedVariant("Xanh", "Không Mic", null, 25, "KZ-ZAX-NOMIC") }
        },

        // ---------- GAMING (Cat 3) ----------
        new SeedItem { Product = new Product {
                Name = "HyperX Cloud III", Brand = "HyperX", Price = 2_490_000, Stock = 35, CategoryId = 3,
                Description = "Tai nghe quốc dân cho game thủ: driver 53mm, mic detachable chống ồn, đệm memory foam đeo 8 tiếng.",
                TechSpecsJson = """{"Driver":"Dynamic 53mm","Impedance":"60 Ohm","Sensitivity":"100dB","Frequency":"10Hz - 21kHz","Connection":"3.5mm / USB-C","ANC":"Không (mic chống ồn)","Weight":"320g","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen-Đỏ", "Mặc định", null, 20, "HYP-C3-BRD"), new SeedVariant("Đen", "Mặc định", null, 15, "HYP-C3-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Logitech G Pro X 2 Lightspeed", Brand = "Logitech", Price = 5_990_000, SalePrice = 5_490_000,
                SaleEndDate = new DateTime(2027, 2, 20), Stock = 16, CategoryId = 3,
                Description = "Flagship esports: driver graphene 50mm, Lightspeed không dây 2.4GHz + BT, pin 50 giờ.",
                TechSpecsJson = """{"Driver":"Graphene 50mm","Impedance":"38 Ohm","Frequency":"20Hz - 20kHz","Connection":"Lightspeed 2.4GHz / BT / 3.5mm","ANC":"Không","Battery":"50 giờ","Weight":"345g","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "LOG-GPX2-BLK"), new SeedVariant("Trắng", "Mặc định", null, 6, "LOG-GPX2-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Razer BlackShark V2 Pro 2024", Brand = "Razer", Price = 4_990_000, Stock = 20, CategoryId = 3,
                Description = "Bản 2024 mic HyperClear siêu nét, driver TriForce 50mm, THX Spatial, pin 70 giờ.",
                TechSpecsJson = """{"Driver":"TriForce 50mm","Impedance":"32 Ohm","Frequency":"12Hz - 28kHz","Connection":"HyperSpeed 2.4GHz / BT","ANC":"Không","Battery":"70 giờ","Weight":"320g","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "RAZ-BSV2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Corsair Virtuoso RGB XT", Brand = "Corsair", Price = 4_290_000, SalePrice = 3_890_000,
                SaleEndDate = new DateTime(2027, 3, 10), Stock = 14, CategoryId = 3,
                Description = "Khung nhôm cao cấp, Slipstream không dây, LED RGB, âm rộng hợp game AAA lẫn nhạc.",
                TechSpecsJson = """{"Driver":"Dynamic 50mm","Impedance":"32 Ohm","Frequency":"20Hz - 40kHz","Connection":"Slipstream / BT / USB","ANC":"Không","Battery":"15 giờ","Weight":"360g","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Xám", "Mặc định", null, 14, "COR-VIRT-GRY") }
        },

        // ---------- SPORT (Cat 4) ----------
        new SeedItem { Product = new Product {
                Name = "Shokz OpenRun Pro 2", Brand = "Shokz", Price = 4_290_000, Stock = 22, CategoryId = 4,
                Description = "Dẫn truyền xương thế hệ 2: nghe nhạc vẫn nghe được xe cộ, chống nước IP55, pin 12 giờ, hợp chạy bộ/đạp xe.",
                TechSpecsJson = """{"Driver":"Bone Conduction DualPitch","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Không","Battery":"12 giờ","Weight":"30g","Type":"Open-ear Sport","WaterResistance":"IP55"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 13, "SHO-ORP2-BLK"), new SeedVariant("Cam", "Mặc định", null, 9, "SHO-ORP2-ORG") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Reflect Aero", Brand = "JBL", Price = 3_290_000, SalePrice = 2_790_000,
                SaleEndDate = new DateTime(2027, 2, 10), Stock = 30, CategoryId = 4,
                Description = "TWS thể thao 6 mic, ANC True Adaptive, vòng cổ Powerfin giữ chắc, chống nước IP68, pin 24 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 6.8mm","Frequency":"20Hz - 20kHz","Connection":"Bluetooth 5.3","ANC":"Có (True Adaptive)","Battery":"8 giờ (24 giờ với case)","Weight":"6.5g mỗi bên","Type":"In-ear Sport","WaterResistance":"IP68"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 18, "JBL-AERO-BLK"), new SeedVariant("Trắng", "Mặc định", null, 12, "JBL-AERO-WHT") }
        },

        // ---------- DAC & AMP (Cat 6) ----------
        new SeedItem { Product = new Product {
                Name = "Fiio K11 DAC/AMP Để Bàn", Brand = "Fiio", Price = 3_290_000, SalePrice = 2_990_000,
                SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 6,
                Description = "DAC/AMP để bàn quốc dân: chip CS43198 kép, công suất 1400mW, màn hình LCD, ngõ 4.4/6.35/RCA, nuôi tốt IEM lẫn over-ear.",
                TechSpecsJson = """{"DAC":"2x CS43198","Output":"1400mW @ 32 Ohm","Inputs":"USB-C / Optical / Coaxial","Outputs":"4.4mm balanced / 6.35mm / RCA","PCM":"32bit/384kHz","DSD":"DSD256","Type":"DAC/AMP để bàn"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "FIO-K11-BLK"), new SeedVariant("Bạc", "Mặc định", null, 8, "FIO-K11-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio KA11 Dongle DAC", Brand = "Fiio", Price = 690_000, Stock = 60, CategoryId = 6,
                Description = "Dongle DAC siêu gọn cho điện thoại: chip CS43131, công suất 245mW, chip khuếch đại kép, dây bện chống nhiễu.",
                TechSpecsJson = """{"DAC":"CS43131","Output":"245mW @ 16 Ohm","Inputs":"USB-C","Outputs":"3.5mm","PCM":"32bit/384kHz","DSD":"DSD128","Type":"Dongle DAC"}"""
            },
            Variants = new() { new SeedVariant("Đen", "USB-C", null, 35, "FIO-KA11-USBC"), new SeedVariant("Đen", "Lightning", null, 25, "FIO-KA11-LTN") }
        },
        new SeedItem { Product = new Product {
                Name = "Moondrop Dawn Pro", Brand = "Moondrop", Price = 990_000, Stock = 45, CategoryId = 6,
                Description = "Dongle 2 chip CS43131, ngõ balanced 4.4mm + 3.5mm, nền đen sạch, hợp IEM khó kéo, có app chỉnh gain.",
                TechSpecsJson = """{"DAC":"2x CS43131","Output":"240mW @ 32 Ohm (4.4mm)","Inputs":"USB-C","Outputs":"4.4mm + 3.5mm","PCM":"32bit/384kHz","DSD":"DSD256","Type":"Dongle DAC"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 45, "MOO-DAWNPRO-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Shanling UA2 Plus", Brand = "Shanling", Price = 1_490_000, Stock = 30, CategoryId = 6,
                Description = "Dongle chip ES9219C, công suất 195mW, màn hình OLED hiển thị sample rate, vỏ nhôm CNC, hợp IEM cao cấp.",
                TechSpecsJson = """{"DAC":"ES9219C","Output":"195mW @ 32 Ohm","Inputs":"USB-C","Outputs":"3.5mm","PCM":"32bit/384kHz","DSD":"DSD128","Type":"Dongle DAC"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 18, "SHA-UA2P-BLK"), new SeedVariant("Xanh", "Mặc định", null, 12, "SHA-UA2P-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio BTR15 Bluetooth DAC/AMP", Brand = "Fiio", Price = 2_490_000, SalePrice = 2_190_000,
                SaleEndDate = new DateTime(2027, 2, 28), Stock = 25, CategoryId = 6,
                Description = "Kẹp áo Bluetooth + USB DAC: chip QCC5125 + 2x ES9219MQ, LDAC/aptX Adaptive, 3.5 + 2.5 balanced, pin 8 giờ.",
                TechSpecsJson = """{"DAC":"2x ES9219MQ","Output":"340mW @ 32 Ohm","Inputs":"Bluetooth 5.1 / USB-C","Outputs":"3.5mm + 2.5mm","PCM":"32bit/384kHz","Battery":"8 giờ","Type":"Bluetooth DAC/AMP"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "FIO-BTR15-BLK"), new SeedVariant("Xanh", "Mặc định", null, 10, "FIO-BTR15-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "iFi Zen DAC V3", Brand = "iFi", Price = 5_490_000, Stock = 12, CategoryId = 6,
                Description = "DAC/AMP để bàn Anh Quốc: chip Burr-Brown, mạch XBass+ và PowerMatch, ngõ 4.4 Pentaconn, âm ấm analog.",
                TechSpecsJson = """{"DAC":"Burr-Brown 16-core","Output":"390mW @ 64 Ohm","Inputs":"USB-C","Outputs":"4.4mm + 6.3mm + RCA","PCM":"32bit/384kHz","DSD":"DSD256","Type":"DAC/AMP để bàn"}"""
            },
            Variants = new() { new SeedVariant("Xám", "Mặc định", null, 12, "IFI-ZENV3-GRY") }
        },

        // ---------- MÁY NGHE NHẠC (Cat 7) ----------
        new SeedItem { Product = new Product {
                Name = "HiBy R3 II", Brand = "HiBy", Price = 4_490_000, Stock = 18, CategoryId = 7,
                Description = "DAP nhỏ gọn bỏ túi: 2x ES9219C, MQA 16x, Bluetooth 2 chiều LDAC, màn hình cảm ứng 3.2 inch, pin 20 giờ.",
                TechSpecsJson = """{"DAC":"2x ES9219C","Output":"260mW @ 32 Ohm","Storage":"MicroSD 2TB","Outputs":"3.5mm + 4.4mm","PCM":"32bit/384kHz","Battery":"20 giờ","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "HIBY-R3II-BLK"), new SeedVariant("Xanh", "Mặc định", null, 8, "HIBY-R3II-GRN") }
        },
        new SeedItem { Product = new Product {
                Name = "Shanling M1s", Brand = "Shanling", Price = 5_990_000, SalePrice = 5_490_000,
                SaleEndDate = new DateTime(2027, 3, 15), Stock = 14, CategoryId = 7,
                Description = "DAP chip ES9038Q2M, hệ điều hành MTouch mượt, USB DAC + Bluetooth receiver, ngõ 2.5/3.5/4.4, pin 12 giờ.",
                TechSpecsJson = """{"DAC":"ES9038Q2M","Output":"650mW @ 32 Ohm (balanced)","Storage":"MicroSD 2TB","Outputs":"2.5 + 3.5 + 4.4mm","PCM":"32bit/768kHz","Battery":"12 giờ","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "SHA-M1S-BLK"), new SeedVariant("Xanh", "Mặc định", null, 6, "SHA-M1S-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Sony NW-A306 Walkman", Brand = "Sony", Price = 8_990_000, Stock = 10, CategoryId = 7,
                Description = "Walkman Android: chip S-Master HX, DSEE Ultimate upscale, pin 36 giờ (FLAC), Wi-Fi stream nhạc số, nhẹ 113g.",
                TechSpecsJson = """{"DAC":"S-Master HX","Output":"35mW + 35mW","Storage":"32GB + MicroSD","Outputs":"3.5mm","PCM":"32bit/384kHz","Battery":"36 giờ","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 6, "SONY-A306-BLK"), new SeedVariant("Xám", "Mặc định", null, 4, "SONY-A306-GRY") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio M11s", Brand = "Fiio", Price = 12_990_000, Stock = 8, CategoryId = 7,
                Description = "DAP Android Snapdragon 660: 2x ES9038Q2M, công suất 670mW balanced, màn 5 inch, Roon Ready, pin 14 giờ.",
                TechSpecsJson = """{"DAC":"2x ES9038Q2M","Output":"670mW @ 32 Ohm (balanced)","Storage":"32GB + MicroSD","Outputs":"2.5 + 3.5 + 4.4mm","PCM":"32bit/384kHz","Battery":"14 giờ","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "FIO-M11S-BLK") }
        },

        // ---------- PHỤ KIỆN (Cat 8) ----------
        new SeedItem { Product = new Product {
                Name = "SpinFit CP100 Eartips", Brand = "SpinFit", Price = 249_000, Stock = 120, CategoryId = 8,
                Description = "Nút tai xoay 360 độ ôm khít ống tai: tăng cách âm, giữ bass, có đủ size S/M/L, hợp hầu hết IEM nozzle 4-5.5mm.",
                TechSpecsJson = """{"Chất liệu":"Silicone y tế","Size":"S / M / L","Nozzle":"4 - 5.5mm","Số lượng":"2 cặp","Type":"Eartip silicone"}"""
            },
            Variants = new() { new SeedVariant("Trong suốt", "Size S", null, 40, "SPF-CP100-S"), new SeedVariant("Trong suốt", "Size M", null, 50, "SPF-CP100-M"), new SeedVariant("Trong suốt", "Size L", null, 30, "SPF-CP100-L") }
        },
        new SeedItem { Product = new Product {
                Name = "Final Audio Type E Eartips", Brand = "Final Audio", Price = 329_000, Stock = 90, CategoryId = 8,
                Description = "Eartip Nhật Bản: silicone 2 độ cứng, âm ấm vocal dày, chống tuột khi vận động, size SS/S/M/L/LL.",
                TechSpecsJson = """{"Chất liệu":"Silicone 2 lớp","Size":"SS / S / M / L / LL","Nozzle":"4 - 6mm","Số lượng":"5 cặp","Type":"Eartip silicone"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Full size (5 cặp)", null, 50, "FIN-TYPEE-BLK"), new SeedVariant("Trắng", "Full size (5 cặp)", null, 40, "FIN-TYPEE-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Comply Foam Tips T-500", Brand = "Comply", Price = 449_000, Stock = 75, CategoryId = 8,
                Description = "Mút bọt biển memory foam: cách âm tốt nhất, êm tai đeo lâu, hợp IEM nozzle lớn (Sony, Campfire...), 3 cặp.",
                TechSpecsJson = """{"Chất liệu":"Memory foam","Size":"S / M / L","Nozzle":"5 - 6.5mm","Số lượng":"3 cặp","Type":"Foam eartip"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Size M (3 cặp)", null, 45, "CMP-T500-M"), new SeedVariant("Đen", "Size L (3 cặp)", null, 30, "CMP-T500-L") }
        },
        new SeedItem { Product = new Product {
                Name = "Dekoni Elite Velour Pads", Brand = "Dekoni", Price = 1_190_000, Stock = 25, CategoryId = 8,
                Description = "Pad nhung thay thế cho Sony XM4/XM5, Bose QC: thoáng mát, giữ nguyên soundstage, memory foam mật độ cao.",
                TechSpecsJson = """{"Chất liệu":"Velour + Memory foam","Tương thích":"Sony WH-1000XM4/XM5, Bose QC","Số lượng":"1 cặp","Type":"Pad thay thế"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Cho Sony XM4/XM5", null, 15, "DEK-VEL-XM5"), new SeedVariant("Đen", "Cho Bose QC", null, 10, "DEK-VEL-BOSE") }
        },
        new SeedItem { Product = new Product {
                Name = "Brainwavz HM5 Pleather Pads", Brand = "Brainwavz", Price = 690_000, Stock = 35, CategoryId = 8,
                Description = "Pad da protein dày 30mm: tăng cách âm và bass, hợp over-ear oval lớn (ATH-M50x, HyperX, Takstar...).",
                TechSpecsJson = """{"Chất liệu":"Protein leather + Memory foam","Kích thước":"110 x 90mm","Số lượng":"1 cặp","Type":"Pad thay thế"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 35, "BRW-HM5-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Hộp Đựng Tai Nghe Chống Sốc", Brand = "TaiNgheVN", Price = 349_000, SalePrice = 290_000,
                SaleEndDate = new DateTime(2027, 4, 30), Stock = 80, CategoryId = 8,
                Description = "Hộp EVA cứng chống sốc, chống nước nhẹ, lưới đựng dây + eartip, vừa over-ear gập gọn và full-size IEM + DAC.",
                TechSpecsJson = """{"Chất liệu":"EVA + Vải ballistic","Kích thước":"22 x 19 x 9cm","Chống nước":"IPX4","Type":"Hộp đựng"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 50, "TNV-CASE-BLK"), new SeedVariant("Xám", "Mặc định", null, 30, "TNV-CASE-GRY") }
        },
        new SeedItem { Product = new Product {
                Name = "Dây IEM Tripowin Zonie 0.78mm", Brand = "Tripowin", Price = 549_000, Stock = 55, CategoryId = 8,
                Description = "Dây đồng OFC mạ bạc 16 lõi: âm sáng chi tiết hơn dây stock, jack 3.5mm, có bản balanced 2.5/4.4mm.",
                TechSpecsJson = """{"Chất liệu":"OFC mạ bạc 16 lõi","Chuẩn cắm":"0.78mm 2-pin","Jack":"3.5mm / 2.5mm / 4.4mm","Chiều dài":"1.2m","Type":"Dây nâng cấp"}"""
            },
            Variants = new() { new SeedVariant("Xám", "Jack 3.5mm", null, 30, "TRI-ZONIE-35"), new SeedVariant("Xám", "Jack 4.4mm balanced", null, 25, "TRI-ZONIE-44") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio UTWS5 APTX Module Bluetooth", Brand = "Fiio", Price = 2_990_000, Stock = 15, CategoryId = 8,
                Description = "Biến IEM có dây thành TWS: chip QCC5141, aptX Adaptive, 2x AK4332, sạc không dây, pin 8+24 giờ, app EQ.",
                TechSpecsJson = """{"Chip":"QCC5141 + 2x AK4332","Chuẩn cắm":"MMCX / 0.78mm","Bluetooth":"5.2 aptX Adaptive","Battery":"8 giờ (32 giờ với case)","Type":"Module Bluetooth"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Chuẩn MMCX", null, 8, "FIO-UTWS5-MMCX"), new SeedVariant("Đen", "Chuẩn 0.78mm", null, 7, "FIO-UTWS5-078") }
        },
        new SeedItem { Product = new Product {
                Name = "Bộ Vệ Sinh Tai Nghe 5 Món", Brand = "TaiNgheVN", Price = 149_000, Stock = 150, CategoryId = 8,
                Description = "Cọ lông mềm, que lấy ráy silicone, khăn microfiber, bóng thổi bụi, hộp đựng mini — giữ tai nghe luôn như mới.",
                TechSpecsJson = """{"Số món":"5","Dùng cho":"In-ear / Over-ear / Earbud","Type":"Bộ vệ sinh"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Mặc định", null, 150, "TNV-CLEAN-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Giá Treo Tai Nghe New Bee", Brand = "New Bee", Price = 290_000, SalePrice = 249_000,
                SaleEndDate = new DateTime(2027, 5, 31), Stock = 65, CategoryId = 8,
                Description = "Giá treo để bàn hợp kim nhôm: đệm silicone chống xước headband, đế chống trượt, chịu tải 1kg, lắp không cần vít.",
                TechSpecsJson = """{"Chất liệu":"Hợp kim nhôm","Chiều cao":"28cm","Tải trọng":"1kg","Type":"Giá treo"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 40, "NWB-STAND-BLK"), new SeedVariant("Bạc", "Mặc định", null, 25, "NWB-STAND-SLV") }
        },

        // ---------- BỔ SUNG 2026 (50 sản phẩm, giá tham khảo TGDD / Xuân Vũ Audio) ----------
        new SeedItem { Product = new Product {
                Name = "Sennheiser Momentum 5 Wireless", Brand = "Sennheiser", Price = 12_490_000, SalePrice = 9_290_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 18, CategoryId = 1,
                Description = "Flagship over-ear mới nhất của Sennheiser: driver 42mm, Hybrid ANC, Dolby Atmos kèm Head Tracking, Hi-Res Audio Wireless, Bluetooth 5.4/LE Audio, pin 57 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 42mm","ANC":"Hybrid ANC","Battery":"57 giờ","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 5.4 / LE Audio / USB-C","Sound":"Dolby Atmos, Head Tracking, Hi-Res Audio Wireless, Snapdragon Sound","App":"Sennheiser Smart Control","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "SEN-M5-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "SEN-M5-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Sennheiser Accentum Wireless", Brand = "Sennheiser", Price = 4_900_000, SalePrice = 2_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 24, CategoryId = 1,
                Description = "Over-ear chống ồn tầm trung của Sennheiser: driver 37mm, ANC, pin 50 giờ, sạc Type-C, app Smart Control, âm cân bằng đặc trưng.",
                TechSpecsJson = """{"Driver":"Dynamic 37mm","ANC":"Có","Battery":"50 giờ","Charge":"Type-C (khoảng 3 giờ)","Connection":"Bluetooth","App":"Sennheiser Smart Control","Weight":"Khoảng 222g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 14, "SEN-ACC-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "SEN-ACC-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Sennheiser HDB 630", Brand = "Sennheiser", Price = 14_900_000, SalePrice = 13_900_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 8, CategoryId = 1,
                Description = "Over-ear Hi-Fi không dây cao cấp của Sennheiser: driver 42mm, Hybrid ANC, Hi-Res Audio, pin 60 giờ khi bật ANC, Bluetooth 5.2.",
                TechSpecsJson = """{"Driver":"Dynamic 42mm","ANC":"Hybrid ANC","Battery":"60 giờ (bật ANC)","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 5.2","Sound":"Hi-Res Audio","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "SEN-HDB630-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Live 780NC", Brand = "JBL", Price = 4_390_000, SalePrice = 3_990_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 22, CategoryId = 1,
                Description = "Over-ear ANC thế hệ mới của JBL: True Adaptive Noise Cancelling 2.0, Dynamic EQ Bass, Hi-Res Audio Wireless, pin khủng 80 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","ANC":"True Adaptive Noise Cancelling 2.0","Battery":"80 giờ","Charge":"Type-C (khoảng 2 giờ)","Sound":"Hi-Res Audio Wireless, JBL Signature Sound, Dynamic EQ Bass","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "JBL-780NC-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "JBL-780NC-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Marshall Major V", Brand = "Marshall", Price = 4_220_000, SalePrice = 3_110_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 26, CategoryId = 9,
                Description = "Over-ear phong cách rock cổ điển: driver 40mm, âm Marshall đặc trưng, pin 100 giờ, thiết kế gập gọn, Bluetooth 5.3.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Battery":"100 giờ","Charge":"Type-C (khoảng 3 giờ)","Connection":"Bluetooth 5.3 / 3.5mm","Sound":"Marshall Signature Sound","Weight":"186g","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 16, "MAR-MAJ5-BLK"), new SeedVariant("Xanh bóng đêm", "Mặc định", null, 10, "MAR-MAJ5-GRN") }
        },
        new SeedItem { Product = new Product {
                Name = "Soundcore Space 2", Brand = "Anker", Price = 2_990_000, SalePrice = 2_590_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 30, CategoryId = 1,
                Description = "Over-ear ANC của Anker Soundcore: driver 40mm, chống ồn chủ động, LDAC Hi-Res, pin 50 giờ (bật ANC) / 70 giờ (tắt ANC), sạc nhanh Type-C.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","ANC":"Có","Battery":"50 giờ (bật ANC) / 70 giờ (tắt ANC)","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth / LDAC","Sound":"Hi-Res Audio","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 16, "ANK-SP2-BLK"), new SeedVariant("Xanh", "Mặc định", null, 14, "ANK-SP2-GRN") }
        },
        new SeedItem { Product = new Product {
                Name = "Beats Studio Pro USB-C", Brand = "Beats", Price = 7_890_000, SalePrice = 7_590_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 14, CategoryId = 1,
                Description = "Over-ear cao cấp của Beats: driver 40mm, ANC, 360 Spatial Sound, kết nối Bluetooth / USB-C / 3.5mm, pin 40 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","ANC":"Có","Battery":"40 giờ","Connection":"Bluetooth / USB-C / 3.5mm","Sound":"360 Spatial Sound","Weight":"260g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "BTS-SP-BLK"), new SeedVariant("Xanh navy", "Mặc định", null, 6, "BTS-SP-NVY") }
        },
        new SeedItem { Product = new Product {
                Name = "Sony WH-CH720N", Brand = "Sony", Price = 2_935_000, SalePrice = 2_190_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 25, CategoryId = 1,
                Description = "Over-ear chống ồn nhẹ nhất của Sony: chip xử lý V1, driver 30mm, DSEE, 360 Reality Audio, pin 50 giờ, trọng lượng 192g.",
                TechSpecsJson = """{"Driver":"Dynamic 30mm","ANC":"Có (bộ xử lý V1)","Battery":"50 giờ","Charge":"Type-C (khoảng 3.5 giờ)","Connection":"Bluetooth 5.2 / 3.5mm","Sound":"DSEE, 360 Reality Audio","Weight":"192g","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "SONY-CH720N-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "SONY-CH720N-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Apple AirPods Max 2", Brand = "Apple", Price = 14_990_000, SalePrice = 14_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 10, CategoryId = 1,
                Description = "Over-ear flagship mới của Apple: chip H2, ANC, Adaptive Audio, Adaptive EQ, âm thanh không gian, cổng USB-C, pin 20 giờ.",
                TechSpecsJson = """{"Chip":"Apple H2","ANC":"Có (Adaptive Audio, Transparency)","Battery":"20 giờ","Charge":"USB-C","Sound":"Spatial Audio, Adaptive EQ","Driver":"Apple custom dynamic","Type":"Over-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 6, "APP-MAX2-BLK"), new SeedVariant("Xanh", "Mặc định", null, 4, "APP-MAX2-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Apple AirPods 5", Brand = "Apple", Price = 3_790_000, SalePrice = 3_390_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 40, CategoryId = 2,
                Description = "TWS mới của Apple: chip H2, ANC mạnh hơn 1.5 lần AirPods 4, Âm thanh thích ứng, Spatial Audio, IP57, pin 4 giờ (20 giờ với hộp sạc).",
                TechSpecsJson = """{"Chip":"Apple H2","ANC":"Có","Battery":"4 giờ / 20 giờ với hộp sạc","Charge":"Type-C","Connection":"Bluetooth 5.3","WaterResistance":"IP57","Sound":"Adaptive Audio, Spatial Audio","Weight":"4.3g mỗi bên","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Mặc định", null, 40, "APP-AP5-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Apple AirPods Pro 3", Brand = "Apple", Price = 6_790_000, SalePrice = 5_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 32, CategoryId = 2,
                Description = "TWS flagship mới của Apple: chip H2, ANC thế hệ mới, Adaptive Audio, Spatial Audio, cảm biến nhịp tim, pin khoảng 8 giờ (32 giờ với hộp sạc).",
                TechSpecsJson = """{"Chip":"Apple H2","ANC":"Có","Battery":"Khoảng 8 giờ (bật ANC) / 32 giờ với hộp sạc","Charge":"MagSafe / Type-C","Sound":"Adaptive Audio, Personalized Spatial Audio","Sensor":"Cảm biến nhịp tim","WaterResistance":"IP57","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Mặc định", null, 32, "APP-APP3-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Samsung Galaxy Buds4 Pro", Brand = "Samsung", Price = 6_790_000, SalePrice = 5_660_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 28, CategoryId = 2,
                Description = "TWS flagship 2026 của Samsung: ANC, âm thanh Hi-Fi, IP57, sạc không dây, Bluetooth 6.1, pin 30 giờ cùng hộp sạc.",
                TechSpecsJson = """{"ANC":"Có","Sound":"Hi-Fi","Battery":"30 giờ (với hộp sạc)","Charge":"Type-C / sạc không dây","Connection":"Bluetooth 6.1","WaterResistance":"IP57","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 16, "SAM-B4P-BLK"), new SeedVariant("Bạc", "Mặc định", null, 12, "SAM-B4P-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Samsung Galaxy Buds3 FE", Brand = "Samsung", Price = 2_990_000, SalePrice = 2_900_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 35, CategoryId = 2,
                Description = "TWS phổ thông của Samsung: ANC, pin 8.5 giờ (30 giờ với hộp sạc), sạc nhanh Type-C, âm thanh cân bằng, hợp hệ sinh thái Galaxy.",
                TechSpecsJson = """{"ANC":"Có","Battery":"8.5 giờ (tắt ANC) / 30 giờ với hộp sạc","Charge":"Type-C (khoảng 1.7 giờ)","Connection":"Bluetooth 5.4","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "SAM-B3FE-BLK"), new SeedVariant("Xám", "Mặc định", null, 15, "SAM-B3FE-GRY") }
        },
        new SeedItem { Product = new Product {
                Name = "Sony WF-1000XM6", Brand = "Sony", Price = 7_990_000, SalePrice = 6_990_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 24, CategoryId = 2,
                Description = "TWS chống ồn flagship mới nhất của Sony: ANC thế hệ mới, pin 8 giờ (12 giờ tắt ANC) + 16 giờ hộp sạc, sạc MagSafe/Type-C, âm thanh Hi-Res.",
                TechSpecsJson = """{"ANC":"Có","Battery":"8 giờ (bật ANC) / 12 giờ (tắt ANC) + 16 giờ hộp sạc","Charge":"MagSafe / Type-C","Connection":"Bluetooth","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 14, "SONY-WF6-BLK"), new SeedVariant("Bạc", "Mặc định", null, 10, "SONY-WF6-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Sennheiser Momentum True Wireless 5", Brand = "Sennheiser", Price = 8_290_000, SalePrice = 7_900_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 16, CategoryId = 2,
                Description = "TWS cao cấp mới của Sennheiser: ANC, pin 6 giờ (12 giờ tắt ANC) + 34 giờ hộp sạc, âm chi tiết, sạc Type-C.",
                TechSpecsJson = """{"ANC":"Có","Battery":"6 giờ (bật ANC) / 12 giờ (tắt ANC) + 34 giờ hộp sạc","Charge":"Type-C (khoảng 1.5 giờ)","Connection":"Bluetooth","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 9, "SEN-MTW5-BLK"), new SeedVariant("Trắng", "Mặc định", null, 7, "SEN-MTW5-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Tour Pro 3", Brand = "JBL", Price = 5_880_000, SalePrice = 4_940_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 18, CategoryId = 2,
                Description = "TWS flagship của JBL: hộp sạc thông minh có màn hình cảm ứng, 360 Spatial Sound, True Adaptive ANC, pin 11 giờ + 44 giờ hộp sạc.",
                TechSpecsJson = """{"ANC":"True Adaptive ANC","Battery":"11 giờ + 44 giờ hộp sạc","Charge":"Type-C (khoảng 2 giờ)","Sound":"360 Spatial Sound","Case":"Smart Charging Case màn hình cảm ứng","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "JBL-TOUR3-BLK"), new SeedVariant("Bạc", "Mặc định", null, 8, "JBL-TOUR3-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Soundcore Liberty 5 Pro", Brand = "Anker", Price = 4_295_000, SalePrice = 3_295_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 30, CategoryId = 2,
                Description = "TWS cao cấp của Anker Soundcore: ANC, pin 6.5 giờ (12 giờ tắt ANC) + 28 giờ hộp sạc, sạc nhanh, âm chi tiết.",
                TechSpecsJson = """{"ANC":"Có","Battery":"6.5 giờ (bật ANC) / 12 giờ (tắt ANC) + 28 giờ hộp sạc (bật ANC)","Charge":"Type-C (khoảng 1 giờ tai nghe / 3 giờ hộp sạc)","Connection":"Bluetooth","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "ANK-L5P-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "ANK-L5P-WHT"), new SeedVariant("Xanh", "Mặc định", null, 8, "ANK-L5P-GRN") }
        },
        new SeedItem { Product = new Product {
                Name = "Huawei FreeBuds 7i", Brand = "Huawei", Price = 1_990_000, SalePrice = 1_790_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 40, CategoryId = 2,
                Description = "TWS tầm trung của Huawei: ANC, driver 11mm, pin 8 giờ + 21 giờ hộp sạc, sạc nhanh Type-C, âm ấm dễ nghe.",
                TechSpecsJson = """{"Driver":"Dynamic 11mm","ANC":"Có","Battery":"8 giờ + 21 giờ hộp sạc","Charge":"Type-C (khoảng 1 giờ)","Connection":"Bluetooth","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Trắng", "Mặc định", null, 22, "HUA-FB7I-WHT"), new SeedVariant("Đen", "Mặc định", null, 18, "HUA-FB7I-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Xiaomi Redmi Buds 8 Pro", Brand = "Xiaomi", Price = 2_490_000, SalePrice = 1_670_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 42, CategoryId = 2,
                Description = "TWS ngon-bổ-rẻ của Redmi: ANC, pin 8 giờ + 33 giờ hộp sạc, sạc nhanh Type-C, âm sống động, kết nối ổn định.",
                TechSpecsJson = """{"ANC":"Có","Battery":"8 giờ + 33 giờ hộp sạc","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth","Type":"In-ear (TWS)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 24, "XIA-RB8P-BLK"), new SeedVariant("Trắng", "Mặc định", null, 18, "XIA-RB8P-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "ASUS ROG Pelta", Brand = "ASUS", Price = 3_290_000, SalePrice = 2_990_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 3,
                Description = "Tai nghe gaming không dây của ASUS ROG: driver 50mm, pin 70 giờ, kết nối 2.4GHz/BT, mic AI khử ồn, hợp PC/PS5/Switch.",
                TechSpecsJson = """{"Driver":"Dynamic 50mm","Battery":"70 giờ","Charge":"Type-C (khoảng 2 giờ)","Connection":"2.4GHz / Bluetooth","Compatibility":"PC / PS4 / PS5 / Switch / Mobile","Mic":"AI Noise-Cancelling","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "ASUS-ROG-PELTA-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "ASUS-ROG-PELTA-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "HyperX Cloud Flight 2", Brand = "HyperX", Price = 3_490_000, SalePrice = 3_090_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 22, CategoryId = 3,
                Description = "Tai nghe gaming không dây của HyperX: driver 50mm, pin 100 giờ (tắt LED), kết nối 2.4GHz + Bluetooth 5.3, hợp PC/PS5/Switch/mobile.",
                TechSpecsJson = """{"Driver":"Dynamic 50mm","Battery":"100 giờ (tắt LED) / 20 giờ (bật LED)","Charge":"Type-C (khoảng 3.5 giờ)","Connection":"2.4GHz / Bluetooth 5.3","Compatibility":"PC / PS4 / PS5 / Switch / Mobile","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 14, "HYP-CF2-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "HYP-CF2-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Razer Barracuda X Chroma", Brand = "Razer", Price = 3_990_000, SalePrice = 3_130_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 18, CategoryId = 3,
                Description = "Tai nghe gaming đa nền tảng của Razer: driver TriForce 40mm, Chroma RGB, pin 70 giờ (tắt LED), SmartSwitch 2.4GHz/BT.",
                TechSpecsJson = """{"Driver":"TriForce 40mm","Battery":"70 giờ (tắt LED) / 35 giờ (bật LED)","Charge":"Type-C (khoảng 4 giờ)","Connection":"2.4GHz / Bluetooth","Lighting":"Razer Chroma RGB","Compatibility":"PC / PS / Switch / Mobile","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "RAZ-BCXR-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "RAZ-BCXR-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Logitech G522 Lightspeed", Brand = "Logitech", Price = 3_995_000, SalePrice = 2_915_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 3,
                Description = "Tai nghe gaming Lightspeed mới của Logitech: driver 40mm, DTS Headphone:X, LIGHTSYNC RGB, pin 40 giờ (LED bật) / 90 giờ (tắt LED), Bluetooth 5.3.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Battery":"40 giờ (LED bật) / 90 giờ (tắt LED)","Charge":"Type-C (khoảng 4 giờ 50 phút)","Connection":"Lightspeed 2.4GHz / Bluetooth 5.3","Sound":"DTS Headphone:X","Lighting":"LIGHTSYNC RGB","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "LOG-G522-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "LOG-G522-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Corsair VOID MAX V2", Brand = "Corsair", Price = 3_890_000, SalePrice = 3_310_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 16, CategoryId = 3,
                Description = "Tai nghe gaming cao cấp của Corsair: Dolby Atmos, pin 70 giờ, đèn RGB, sạc nhanh Type-C, âm vòm rộng hợp game AAA.",
                TechSpecsJson = """{"Battery":"70 giờ","Charge":"Type-C (khoảng 1.5 giờ)","Sound":"Dolby Atmos","Lighting":"RGB","Connection":"Wireless 2.4GHz / Bluetooth","Compatibility":"PC / Mac / PS / Mobile","Type":"Over-ear Gaming"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 16, "COR-VOIDMAX2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Shokz OpenSwim Pro", Brand = "Shokz", Price = 6_490_000, SalePrice = 5_190_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 18, CategoryId = 4,
                Description = "Tai nghe truyền âm qua xương chuyên bơi lội: IP68, bộ nhớ MP3 32GB, Bluetooth 5.4, pin 9 giờ, nghe nhạc dưới nước không cần điện thoại.",
                TechSpecsJson = """{"Driver":"Bone conduction","Battery":"9 giờ","Charge":"Cảm ứng từ (khoảng 1.5 giờ)","Connection":"Bluetooth 5.4 / MP3 32GB","WaterResistance":"IP68","Type":"Open-ear Sport"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "SHO-OSWP-BLK"), new SeedVariant("Xanh", "Mặc định", null, 8, "SHO-OSWP-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Shokz OpenFit 2+", Brand = "Shokz", Price = 5_590_000, SalePrice = 4_750_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 22, CategoryId = 4,
                Description = "Tai nghe open-ear thể thao của Shokz: không bịt tai, DualBoost, Dolby Audio, pin 11 giờ + 48 giờ hộp sạc.",
                TechSpecsJson = """{"Driver":"DualBoost","Battery":"11 giờ + 48 giờ hộp sạc","Charge":"Type-C (khoảng 1 giờ tai nghe / 1.6 giờ hộp sạc)","Sound":"Dolby Audio","Connection":"Bluetooth","Type":"Open-ear Sport"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "SHO-OF2P-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "SHO-OF2P-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Beats Powerbeats Pro 2", Brand = "Beats", Price = 6_390_000, SalePrice = 5_790_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 4,
                Description = "TWS thể thao flagship của Beats: chip Apple H2, ANC, Spatial Audio, cảm biến nhịp tim, móc tai chắc chắn, pin 10 giờ + 45 giờ hộp sạc.",
                TechSpecsJson = """{"Chip":"Apple H2","ANC":"Có","Battery":"10 giờ + 45 giờ hộp sạc","Charge":"Type-C","Sound":"Spatial Audio, Adaptive EQ","Sensor":"Cảm biến nhịp tim","Type":"In-ear Sport"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "BTS-PBP2-BLK"), new SeedVariant("Cam", "Mặc định", null, 8, "BTS-PBP2-ORG") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Endurance Pace", Brand = "JBL", Price = 1_990_000, Stock = 34, CategoryId = 4,
                Description = "Tai nghe thể thao open-ear của JBL: driver 18x11mm, JBL OpenSound, IP68, Bluetooth 5.4, pin 10 giờ, nghe nhạc vẫn nghe môi trường.",
                TechSpecsJson = """{"Driver":"18 x 11mm","Battery":"10 giờ","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 5.4","WaterResistance":"IP68","Sound":"JBL OpenSound","Type":"Open-ear Sport"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "JBL-ENDPACE-BLK"), new SeedVariant("Xanh", "Mặc định", null, 14, "JBL-ENDPACE-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Sennheiser IE 200", Brand = "Sennheiser", Price = 4_120_000, SalePrice = 3_950_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 5,
                Description = "IEM Hi-Fi của Sennheiser: driver TrueResponse 7mm, âm chi tiết cân bằng, dây MMCX thay được jack 3.5mm, đeo nhỏ gọn thoải mái.",
                TechSpecsJson = """{"Driver":"Dynamic 7mm TrueResponse","Impedance":"18 Ohm","Sensitivity":"119dB","Frequency":"6Hz - 20kHz","Connection":"MMCX / 3.5mm","Cable":"1.2m","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "SEN-IE200-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Moondrop Chu III", Brand = "Moondrop", Price = 750_000, SalePrice = 650_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 70, CategoryId = 5,
                Description = "IEM mới của Moondrop: driver dynamic 10mm màng nhôm-magiê, vỏ hợp kim kẽm, âm cân bằng vượt tầm giá, dây 2-pin 0.78mm.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Impedance":"16 Ohm","Sensitivity":"118dB","Frequency":"12Hz - 50kHz","Connection":"2-pin 0.78mm / 3.5mm","THD":"≤0.1%","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 70, "MOO-CHU3-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Moondrop Starfield III", Brand = "Moondrop", Price = 4_050_000, SalePrice = 3_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 24, CategoryId = 5,
                Description = "IEM lai 2 dynamic driver của Moondrop: màng gỗ 10mm + màng DLC 7.8mm, âm chi tiết giàu nhạc tính, dây OCC 2-pin, có bản 4.4mm.",
                TechSpecsJson = """{"Driver":"10mm màng gỗ + 7.8mm DLC","Impedance":"7.7 Ohm","Sensitivity":"119dB","Frequency":"12Hz - 44kHz","Connection":"2-pin 0.78mm / 3.5mm / 4.4mm / USB-C","Cable":"Đồng OCC","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 24, "MOO-SF3-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Truthear Pure", Brand = "Truthear", Price = 2_390_000, SalePrice = 1_790_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 30, CategoryId = 5,
                Description = "IEM lai 1DD + 3BA của Truthear: âm chi tiết, nền tối sạch, treble mượt, trở kháng thấp dễ kéo bằng điện thoại hoặc DAC nhỏ.",
                TechSpecsJson = """{"Driver":"1DD + 3BA","Impedance":"13.8 Ohm","Sensitivity":"124dB","Frequency":"7Hz - 40kHz","Micro":"Không","Connection":"2-pin 0.78mm / 3.5mm","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 18, "TRU-PURE-BLK"), new SeedVariant("Xanh", "Mặc định", null, 12, "TRU-PURE-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "7Hz x Crinacle Zero: 3", Brand = "7Hz", Price = 890_000, SalePrice = 790_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 60, CategoryId = 5,
                Description = "IEM collab 7Hz và Crinacle: âm neutral chuẩn studio, driver dynamic, có mic, dây 2-pin 0.78mm, lựa chọn tối ưu dưới 1 triệu.",
                TechSpecsJson = """{"Driver":"Dynamic","Impedance":"30 Ohm","Sensitivity":"105dB","Frequency":"10Hz - 20kHz","Micro":"Có","Connection":"2-pin 0.78mm / 3.5mm","Weight":"9g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Xanh", "Mặc định", null, 36, "7HZ-Z3-BLU"), new SeedVariant("Đen", "Mặc định", null, 24, "7HZ-Z3-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Kefine Klean SV", Brand = "Kefine", Price = 1_450_000, SalePrice = 1_350_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 32, CategoryId = 5,
                Description = "IEM dynamic 10mm của Kefine: âm tự nhiên, ống dẫn âm thay đổi chất âm (đen/vàng/bạc), dây 2-pin 0.78mm, phụ kiện phong phú.",
                TechSpecsJson = """{"Driver":"Dynamic 10mm","Impedance":"32 Ohm","Sensitivity":"107dB","Frequency":"20Hz - 20kHz","Connection":"2-pin 0.78mm / 3.5mm","Weight":"10g mỗi bên","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 20, "KEF-KLEAN-SLV"), new SeedVariant("Đen", "Mặc định", null, 12, "KEF-KLEAN-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "KZ ZS10 Pro 2", Brand = "KZ", Price = 1_350_000, SalePrice = 990_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 55, CategoryId = 5,
                Description = "IEM 1DD + 4BA của KZ: âm V-shape sôi động, có mic, dây mạ bạc 2-pin 0.78mm, cấu hình driver mạnh trong tầm giá.",
                TechSpecsJson = """{"Driver":"1DD + 4BA","Impedance":"25-28 Ohm","Sensitivity":"108dB","Frequency":"20Hz - 40kHz","Micro":"Có","Connection":"2-pin 0.78mm / 3.5mm","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Có Mic", null, 30, "KZ-ZS10P2-MIC"), new SeedVariant("Xanh", "Có Mic", null, 25, "KZ-ZS10P2-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "Kiwi Ears Orchestra II", Brand = "Kiwi Ears", Price = 9_490_000, SalePrice = 8_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 10, CategoryId = 5,
                Description = "IEM flagship 10 Balanced Armature của Kiwi Ears: crossover 4-way, âm chi tiết giàu lực, dây đồng mạ bạc 2-pin, jack module 3.5/4.4mm.",
                TechSpecsJson = """{"Driver":"10 Balanced Armature","Crossover":"4-way","Impedance":"150 Ohm","Sensitivity":"110dB","Frequency":"20Hz - 20kHz","Connection":"2-pin 0.78mm / 3.5mm / 4.4mm","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Xanh", "Mặc định", null, 10, "KIWI-ORCH2-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "ZiiGaat Doscinco", Brand = "ZiiGaat", Price = 7_250_000, SalePrice = 6_590_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 12, CategoryId = 5,
                Description = "IEM lai 2DD + 3BA của ZiiGaat: bass sâu kiểm soát, mid dày, treble thoáng, âm trường rộng, dây 2-pin, có bản 3.5/4.4mm.",
                TechSpecsJson = """{"Driver":"2DD 10mm + 2BA Sonion + 1BA Knowles","Impedance":"11 Ohm","Sensitivity":"104dB","Connection":"2-pin 0.78mm / 3.5mm / 4.4mm","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 7, "ZII-DOSC-BLK"), new SeedVariant("Xanh", "Mặc định", null, 5, "ZII-DOSC-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "ThieAudio Hype 4 MKII", Brand = "ThieAudio", Price = 10_790_000, Stock = 10, CategoryId = 5,
                Description = "IEM flagship của ThieAudio: 2 dynamic 8mm + 4 Balanced Armature Knowles, crossover 4-way, âm chi tiết uy lực, jack module 3.5/4.4mm.",
                TechSpecsJson = """{"Driver":"2DD 8mm + 4BA Knowles","Impedance":"18 Ohm","Sensitivity":"101dB","Frequency":"5Hz - 22kHz","Crossover":"4-way","Connection":"2-pin 0.78mm / 3.5mm / 4.4mm","Type":"IEM có dây"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 6, "THI-HYPE4M2-BLK"), new SeedVariant("Vàng", "Mặc định", null, 4, "THI-HYPE4M2-GLD") }
        },
        new SeedItem { Product = new Product {
                Name = "Topping DX3 Pro+", Brand = "Topping", Price = 5_450_000, SalePrice = 4_250_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 16, CategoryId = 6,
                Description = "DAC/AMP để bàn quốc dân của Topping: chip ES9038Q2M, Bluetooth 5.0 LDAC, công suất 1500mW@32Ω, âm trung thực, nguồn mạnh.",
                TechSpecsJson = """{"DAC":"ES9038Q2M","Bluetooth":"5.0 (QCC5125, LDAC/aptX HD)","Output":"1500mW @ 32 Ohm / 160mW @ 300 Ohm","Inputs":"USB / Optical / Coaxial / Bluetooth","Outputs":"6.35mm / RCA","PCM":"32bit/768kHz","DSD":"DSD512","Type":"DAC/AMP để bàn"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "TOP-DX3P-BLK"), new SeedVariant("Bạc", "Mặc định", null, 6, "TOP-DX3P-SLV") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio K11 R2R", Brand = "Fiio", Price = 4_700_000, Stock = 14, CategoryId = 6,
                Description = "DAC/AMP để bàn R2R của Fiio: DAC R2R tự phát triển, âm analog tự nhiên, công suất mạnh, màn hình, ngõ 4.4/6.35/RCA.",
                TechSpecsJson = """{"DAC":"R2R FiiO","AMP":"SGM8262 x2","Inputs":"USB-C / Optical / Coaxial","Outputs":"4.4mm balanced / 6.35mm / RCA","PCM":"32bit/384kHz","DSD":"DSD256","Gain":"Low / Medium / High","Weight":"Khoảng 420g","Type":"DAC/AMP để bàn"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 8, "FIO-K11R2R-SLV"), new SeedVariant("Đen", "Mặc định", null, 6, "FIO-K11R2R-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "iFi ZEN Air DAC 2", Brand = "iFi Audio", Price = 3_800_000, Stock = 12, CategoryId = 6,
                Description = "DAC/AMP để bàn của iFi Audio: công suất 484mW@64Ω (4.4mm), dải động 118dBA, PCM 384kHz/DSD256, ngõ 4.4/6.3/RCA, âm ấm tự nhiên.",
                TechSpecsJson = """{"Output":"≥484mW @ 64 Ohm (4.4mm) / 286mW @ 32 Ohm (6.3mm)","Dynamic Range":"118dBA","SNR":"118dBA","PCM":"32bit/384kHz","DSD":"DSD256","Outputs":"4.4mm / 6.3mm / RCA","Power":"USB-C 5V","Weight":"315g","Type":"DAC/AMP để bàn"}"""
            },
            Variants = new() { new SeedVariant("Xám", "Mặc định", null, 8, "IFI-ZENAIR2-GRY"), new SeedVariant("Đen", "Mặc định", null, 4, "IFI-ZENAIR2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Moondrop Dawn Pro 2", Brand = "Moondrop", Price = 1_650_000, SalePrice = 1_490_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 40, CategoryId = 6,
                Description = "Dongle DAC/AMP mới của Moondrop: ngõ 3.5mm + 4.4mm balanced, 124+124mW@16Ω, dải động 132dB, THD+N 0.00014%, ngõ 3.5 hỗ trợ mic.",
                TechSpecsJson = """{"Outputs":"3.5mm single-ended / 4.4mm balanced","Power":"124+124mW @ 16 Ohm","Dynamic Range":"132dB","THD+N":"0.00014%","Inputs":"USB-C","Mic":"Hỗ trợ trên ngõ 3.5mm","Type":"Dongle DAC"}"""
            },
            Variants = new() { new SeedVariant("Bạc", "Mặc định", null, 24, "MOO-DAWNPRO2-SLV"), new SeedVariant("Đen", "Mặc định", null, 16, "MOO-DAWNPRO2-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Qudelix-5K", Brand = "Qudelix", Price = 2_950_000, SalePrice = 2_790_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 22, CategoryId = 6,
                Description = "Bluetooth DAC/AMP kẹp áo huyền thoại: 2x ES9219C, QCC5124, LDAC/aptX Adaptive, 10-band PEQ, 3.5mm + 2.5mm balanced, pin 6-20 giờ.",
                TechSpecsJson = """{"DAC":"Dual ES9219C","Bluetooth":"QCC5124 5.0 (LDAC/aptX Adaptive/AAC)","Output":"80mW/kênh @ 3.5mm / 240mW/kênh @ 2.5mm","Outputs":"3.5mm / 2.5mm balanced","Battery":"6 - 20 giờ","EQ":"10-band PEQ/GEQ","USB DAC":"96kHz/24-bit","Type":"Bluetooth DAC/AMP"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "QDL-5K-BLK"), new SeedVariant("Xám", "Mặc định", null, 10, "QDL-5K-GRY") }
        },
        new SeedItem { Product = new Product {
                Name = "HiBy R4", Brand = "HiBy", Price = 6_950_000, SalePrice = 5_750_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 14, CategoryId = 7,
                Description = "DAP Android của HiBy: 4x ES9018C2M, Snapdragon 665, Android 12, màn hình lớn, microSD 2TB, ngõ 3.5/4.4mm, PCM 768kHz/DSD256.",
                TechSpecsJson = """{"DAC":"4x ES9018C2M","SoC":"Snapdragon 665","OS":"Android 12","RAM":"3GB / 32GB + microSD 2TB","Outputs":"3.5mm / 4.4mm balanced","PCM":"32bit/768kHz","DSD":"DSD256","WiFi":"2.4GHz / 5GHz","Weight":"231g","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 6, "HIBY-R4-BLK"), new SeedVariant("Bạc", "Mặc định", null, 4, "HIBY-R4-SLV"), new SeedVariant("Cam", "Mặc định", null, 4, "HIBY-R4-ORG") }
        },
        new SeedItem { Product = new Product {
                Name = "Shanling M0 Pura", Brand = "Shanling", Price = 3_490_000, SalePrice = 2_650_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 18, CategoryId = 7,
                Description = "DAP siêu nhỏ gọn của Shanling: 2x CS43131, màn cảm ứng 1.54 inch, Bluetooth 2 chiều LDAC, PCM 384kHz/DSD128, ngõ 3.5mm kiêm balanced 250mW, nặng 35.8g.",
                TechSpecsJson = """{"DAC":"Dual CS43131","PCM":"32bit/384kHz","DSD":"DSD128","Outputs":"3.5mm (balanced với adapter, 250mW @ 32 Ohm)","Bluetooth":"2 chiều LDAC/aptX/AAC","Screen":"1.54 inch cảm ứng","Weight":"35.8g","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "SHA-M0P-BLK"), new SeedVariant("Cam", "Mặc định", null, 8, "SHA-M0P-ORG") }
        },
        new SeedItem { Product = new Product {
                Name = "Fiio Snowsky Disc", Brand = "Fiio", Price = 2_700_000, Stock = 16, CategoryId = 7,
                Description = "DAP nhỏ gọn phong cách đĩa than của Fiio Snowsky: 2x CS43131, màn LCD 1.8 inch, microSD 2TB, ngõ 3.5mm + 4.4mm balanced, Wi-Fi/AirPlay.",
                TechSpecsJson = """{"DAC":"2x CS43131","SoC":"Ingenic X2000","Screen":"LCD 1.8 inch 360x360","Storage":"microSD 2TB","Outputs":"3.5mm / 4.4mm balanced","WiFi":"2.4GHz / AirPlay","Weight":"Khoảng 77.2g","Type":"Máy nghe nhạc (DAP)"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "FIO-SDISC-BLK"), new SeedVariant("Xanh", "Mặc định", null, 5, "FIO-SDISC-BLU"), new SeedVariant("Hồng", "Mặc định", null, 3, "FIO-SDISC-PNK") }
        },
        new SeedItem { Product = new Product {
                Name = "SpinFit CP145 Eartips", Brand = "SpinFit", Price = 170_000, SalePrice = 125_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 100, CategoryId = 8,
                Description = "Eartip xoay 360 độ của SpinFit cho ống tai 4.5-5.5mm: tăng cách âm, giữ bass, silicone y tế êm tai, đủ size S/M/L.",
                TechSpecsJson = """{"Chất liệu":"Silicone y tế","Size":"S / M / L","Nozzle":"4.5 - 5.5mm","Số lượng":"1 đôi","Type":"Eartip silicone"}"""
            },
            Variants = new() { new SeedVariant("Trong suốt", "Size S", null, 30, "SPF-CP145-S"), new SeedVariant("Trong suốt", "Size M", null, 40, "SPF-CP145-M"), new SeedVariant("Trong suốt", "Size L", null, 30, "SPF-CP145-L") }
        },
        new SeedItem { Product = new Product {
                Name = "Azla SednaEarfit Origin Eartips", Brand = "Azla", Price = 350_000, SalePrice = 299_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 60, CategoryId = 8,
                Description = "Eartip silicone y tế Hàn Quốc của Azla: 6 size SS/S/MS/M/ML/L, kèm adapter, âm cân bằng chi tiết, bám tai tốt.",
                TechSpecsJson = """{"Chất liệu":"Silicone y tế","Size":"SS / S / MS / M / ML / L","Xuất xứ":"Hàn Quốc","Phụ kiện":"Kèm adapter","Type":"Eartip silicone"}"""
            },
            Variants = new() { new SeedVariant("Trong suốt", "Size S", null, 20, "AZL-ORIG-S"), new SeedVariant("Trong suốt", "Size M", null, 20, "AZL-ORIG-M"), new SeedVariant("Trong suốt", "Size L", null, 20, "AZL-ORIG-L") }
        },
        new SeedItem { Product = new Product {
                Name = "Đệm Pad Tai Nghe Sony WH-1000XM5", Brand = "TaiNgheVN", Price = 350_000, SalePrice = 299_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 45, CategoryId = 8,
                Description = "Bộ đệm tai thay thế cho Sony WH-1000XM5: da tổng hợp + memory foam, 1 cặp, màu đen, lắp dễ, êm ái và giữ bass tốt.",
                TechSpecsJson = """{"Chất liệu":"Da tổng hợp + Memory foam","Tương thích":"Sony WH-1000XM5","Màu sắc":"Đen","Số lượng":"1 cặp","Type":"Pad thay thế"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 45, "TNV-PAD-XM5-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Tangzu Tang Sancai Eartips", Brand = "Tangzu", Price = 120_000, SalePrice = 55_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 120, CategoryId = 8,
                Description = "Nút tai silicone lỗ hẹp của Tangzu: thiết kế 2 tầng đeo sâu, 3 size S/M/L (vàng/xanh lá/xanh dương), âm chi tiết, êm tai.",
                TechSpecsJson = """{"Chất liệu":"Silicone y tế","Size":"S (13.4x11mm) / M (14.4x11mm) / L (15.4x11mm)","Màu sắc":"Vàng / Xanh lá / Xanh dương","Type":"Eartip silicone"}"""
            },
            Variants = new() { new SeedVariant("Vàng", "Size S", null, 40, "TAN-SANCAI-S"), new SeedVariant("Xanh lá", "Size M", null, 45, "TAN-SANCAI-M"), new SeedVariant("Xanh dương", "Size L", null, 35, "TAN-SANCAI-L") }
        },

        // ---------- ON-EAR (Cat 9) ----------
        new SeedItem { Product = new Product {
                Name = "Sony WH-CH520", Brand = "Sony", Price = 1_265_000, SalePrice = 890_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 25, CategoryId = 9,
                Description = "On-ear giá tốt của Sony: driver 30mm, pin 50 giờ, sạc nhanh Type-C, Bluetooth 5.2, âm cân bằng dễ nghe, trọng lượng nhẹ 147g.",
                TechSpecsJson = """{"Driver":"Dynamic 30mm","Battery":"50 giờ","Charge":"Type-C (khoảng 3 giờ)","Connection":"Bluetooth 5.2","Mic":"ENC khử ồn cuộc gọi","Weight":"147g","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 15, "SONY-CH520-BLK"), new SeedVariant("Trắng", "Mặc định", null, 10, "SONY-CH520-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Beats Solo 4", Brand = "Beats", Price = 4_890_000, SalePrice = 3_990_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 14, CategoryId = 9,
                Description = "On-ear cao cấp của Beats: driver 40mm, pin 50 giờ, Personalized Spatial Audio, kết nối Bluetooth và jack 3.5mm, sạc nhanh Type-C.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","Battery":"50 giờ","Charge":"Type-C (sạc nhanh)","Connection":"Bluetooth / 3.5mm","Sound":"Personalized Spatial Audio","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 8, "BTS-SOLO4-BLK"), new SeedVariant("Xanh", "Mặc định", null, 6, "BTS-SOLO4-BLU") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Live 680NC", Brand = "JBL", Price = 3_290_000, SalePrice = 2_690_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 20, CategoryId = 9,
                Description = "On-ear chống ồn thế hệ mới của JBL: True Adaptive ANC 2.0, driver 40mm, Hi-Res Audio Wireless, JBL Spatial Sound, Bluetooth 6.0, pin 80 giờ.",
                TechSpecsJson = """{"Driver":"Dynamic 40mm","ANC":"True Adaptive Noise Cancelling 2.0","Battery":"80 giờ","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 6.0","Sound":"Hi-Res Audio Wireless, JBL Spatial Sound, Smart Ambient Aware","App":"Personi-Fi 3.0","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 12, "JBL-680NC-BLK"), new SeedVariant("Trắng", "Mặc định", null, 8, "JBL-680NC-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "Marshall Milton A.N.C.", Brand = "Marshall", Price = 5_990_000, SalePrice = 4_450_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 10, CategoryId = 9,
                Description = "On-ear chống ồn mới của Marshall: ANC, chế độ xuyên âm, Spatial Audio, Bluetooth 6.0, pin 80 giờ (50 giờ bật ANC), sạc nhanh Type-C.",
                TechSpecsJson = """{"ANC":"Active Noise Cancelling","Battery":"80 giờ (tắt ANC) / 50 giờ (bật ANC)","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 6.0","Sound":"ANC, Transparency, Spatial Audio","App":"Marshall Bluetooth","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 10, "MAR-MILTON-BLK") }
        },
        new SeedItem { Product = new Product {
                Name = "Sony MDR-ZX110AP", Brand = "Sony", Price = 530_000, SalePrice = 370_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 50, CategoryId = 9,
                Description = "On-ear có dây giá mềm của Sony: driver dynamic neodymium 30mm, jack 3.5mm, dây 1.2m tích hợp mic, gập gọn mang theo, hợp học online và nghe nhạc.",
                TechSpecsJson = """{"Driver":"Dynamic Neodymium 30mm","Connection":"3.5mm","Cable":"1.2m","Micro":"Có (inline mic)","Foldable":"Có","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 30, "SONY-ZX110AP-BLK"), new SeedVariant("Trắng", "Mặc định", null, 20, "SONY-ZX110AP-WHT") }
        },
        new SeedItem { Product = new Product {
                Name = "JBL Tune 520BT", Brand = "JBL", Price = 1_360_000, SalePrice = 820_000, SaleEndDate = new DateTime(2027, 3, 31), Stock = 35, CategoryId = 9,
                Description = "On-ear không dây quốc dân của JBL: driver 33mm, JBL Pure Bass Sound, pin 57 giờ, sạc nhanh Type-C, Bluetooth 5.3.",
                TechSpecsJson = """{"Driver":"Dynamic 33mm","Battery":"57 giờ","Charge":"Type-C (khoảng 2 giờ)","Connection":"Bluetooth 5.3","Sound":"JBL Pure Bass Sound","Weight":"Khoảng 157g","Type":"On-ear"}"""
            },
            Variants = new() { new SeedVariant("Đen", "Mặc định", null, 20, "JBL-T520BT-BLK"), new SeedVariant("Trắng", "Mặc định", null, 15, "JBL-T520BT-WHT") }
        },
    };
}
