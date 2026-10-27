using TaiNgheVN.Core.Entities;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Mở rộng catalog: ~30 sản phẩm đa dạng (Over-ear, TWS, IEM có dây, Gaming, Sport).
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
    };
}
