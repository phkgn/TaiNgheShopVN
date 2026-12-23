# Thiết kế upload sản phẩm theo SKU bằng CSV/Excel (upsert)

Ngày: 2026-12-23
Trạng thái: chờ duyệt

## Mục đích và nguyên tắc nền

Tính năng phụ trợ giúp Admin/Manager nạp hoặc cập nhật nhiều sản phẩm trong một lần bằng file CSV/XLSX, thay cho nhập tay từng sản phẩm.

Đây chỉ là một đường nhập liệu khác của dữ liệu sản phẩm, không tạo nghiệp vụ mới và không được làm lệch hệ thống hiện có:

- Không đổi schema, không migration, không thêm thư viện. Dùng ClosedXML 0.102.3 đã có (`TaiNgheVN.Web.csproj:9`), `System.IO.Compression` có sẵn trong .NET 8, các service hiện có.
- Mọi ràng buộc dữ liệu của form tạo/sửa sản phẩm áp dụng y nguyên: giới hạn độ dài ở `Product.cs` và `ValidateProductMetadata`, danh mục phải tồn tại (`ValidateCategoryExistsAsync`), SKU duy nhất (`ProductVariant.cs:40-43`, `AppDbContext.cs:271-272`), luật biến thể và SKU dùng cho sản phẩm khác ở `ProductsController.cs:437-460,525-533`.
- Mọi thay đổi tồn kho đi qua `StockService.AdjustAsync` để có `StockLog`, đồng bộ `Product.Stock` và đổi `ConcurrencyStamp`, giống form Edit (`ProductsController.cs:668-697`).
- Không đổi hành vi trang sản phẩm, giỏ hàng, tìm kiếm hay form tạo/sửa hiện tại. Sản phẩm import xong là sản phẩm thật, hiện trên shop ngay như nhập tay.

## Phạm vi bản đầu

- Upsert theo SKU: SKU đã có thì cập nhật, chưa có thì tạo mới.
- Một dòng là một biến thể, nhận diện bằng SKU.
- File mẫu tải từ trang Admin. Upload file dữ liệu kèm ZIP ảnh (hoặc chọn nhiều file ảnh trực tiếp).
- Xem trước (Preview) trước khi ghi. Chỉ ghi các dòng hợp lệ, bỏ qua dòng lỗi, nút xác nhận ghi rõ số dòng sẽ ghi và số dòng bỏ qua.
- Sau khi ghi, tải file kết quả CSV có cột lỗi để sửa. Khi upload lại, cột `error` bị bỏ qua.
- Xuất dữ liệu sản phẩm hiện có ra CSV/XLSX dùng đúng bộ cột của file mẫu để sửa rồi upload lại: thêm dòng mới hoặc sửa giá/tồn/thuộc tính biến thể. Sửa thông tin cấp sản phẩm trong file xuất không được hỗ trợ ở bản đầu.

Ngoài phạm vi: nhúng ảnh vào Excel, tải ảnh từ URL, tự chuyển WebP, cột trạng thái Draft, tự tạo danh mục, giá sale, import chạy nền, xóa/thay ảnh cũ bằng file, tính năng nhân bản riêng, sửa thông tin sản phẩm đã có bằng file.

## File mẫu và các cột

Đọc cột theo tên tiêu đề (trim, không phân biệt hoa thường), không theo vị trí. Chỉ bắt buộc có cột `sku`; cột khác thiếu được coi là trống. Cột lạ bị bỏ qua. Đọc file CSV UTF-8 (có BOM) hoặc XLSX. Template XLSX có thêm sheet `DanhMuc` liệt kê tên danh mục hiện có và giải thích `price_type`; template CSV chỉ có tiêu đề và vài dòng mẫu.

Quy tắc áp dụng: mỗi ô có giá trị khác rỗng được kiểm tra theo giới hạn hiện có; ô trống hoặc thiếu header thì không ghi đè giá trị cũ (khi cập nhật) và dùng mặc định ghi rõ dưới đây (khi tạo mới). Riêng sản phẩm mới cần đủ trường bắt buộc.

| Cột | Khi tạo mới | Khi cập nhật | Quy tắc |
|---|---|---|---|
| `sku` | Bắt buộc | Bắt buộc | Trim, 1–50 ký tự, không trùng trong file (không phân biệt hoa thường). Khóa upsert |
| `product_name` | Bắt buộc | Tùy chọn | Trim, tối đa 200 ký tự. Có giá trị thì sau chuẩn hóa phải khớp sản phẩm đang chứa SKU; lệch thì lỗi dòng |
| `brand` | Tùy chọn, trống = null | Tùy chọn | Tối đa 100 ký tự. Với sản phẩm đã có: có giá trị mà khác giá trị hiện tại thì lỗi dòng; trống = giữ |
| `category_name` | Tùy chọn, trống = null | Tùy chọn | Phải khớp tên một danh mục hiện có sau chuẩn hóa; không tự tạo. Với sản phẩm đã có: khác danh mục hiện tại thì lỗi; trống = giữ |
| `description` | Tùy chọn | Tùy chọn | Tối đa 20.000 ký tự. Với sản phẩm đã có: khác hiện tại thì lỗi; trống = giữ |
| `tech_specs` | Tùy chọn | Tùy chọn | Dạng `Tên: Giá trị; Tên 2: Giá trị 2`, chuyển thành JSON `Dictionary<string,string>` để lưu `TechSpecsJson`; tối đa 4.000 ký tự sau chuyển. Mỗi mục tách theo dấu `;` đầu tiên, cặp tách theo dấu `:` đầu tiên; cú pháp sai là lỗi dòng. Với sản phẩm đã có: khác hiện tại thì lỗi; trống = giữ |
| `product_price` | Bắt buộc khi tạo sản phẩm mới | Tùy chọn | Giá sản phẩm `Product.Price`, > 0. Với sản phẩm đã có: trống = giữ; có mà khác `Product.Price` thì lỗi dòng |
| `color` | Bắt buộc | Tùy chọn | Trim, tối đa 50 ký tự; trống khi cập nhật = giữ |
| `option_name` | Bắt buộc | Tùy chọn | Trim, tối đa 100 ký tự; trống khi cập nhật = giữ |
| `price_type` | Tùy chọn, trống = `fixed` | Tùy chọn, trống = giữ | Chỉ `fixed`, `base`, `extra` |
| `price` | Bắt buộc khi `fixed` | Tùy chọn | Chỉ dùng khi `price_type` là `fixed`: số nguyên > 0. Với `base`/`extra`, nếu có giá trị thì lỗi dòng; trống khi cập nhật = giữ |
| `extra_price` | Bắt buộc khi `extra` | Tùy chọn | Chỉ dùng khi `price_type` là `extra`: số nguyên ≥ 0. Với `fixed`/`base`, nếu có giá trị thì lỗi dòng; trống khi cập nhật = giữ |
| `stock` | Tùy chọn, trống = 0 | Tùy chọn, trống = giữ | Số nguyên ≥ 0. Chỉ Admin được làm thay đổi tồn kho; non-Admin có yêu cầu đổi tồn thì lỗi dòng theo đúng thông báo form Edit |

Giá trị số: giá nhận `8490000`, `8.490.000`, `8,490,000` (chỉ dấu phân cách nghìn đúng nhóm 3 chữ số) và parse theo InvariantCulture sau khi bỏ dấu; tràn `long` hoặc âm là lỗi dòng. Tồn kho chỉ nhận chuỗi chữ số.

Khi tạo sản phẩm mới từ nhiều dòng cùng `product_name`, `product_price`, `brand`, `category_name`, `description`, `tech_specs` lấy theo dòng đầu tiên có giá trị; các dòng khác có giá trị khác thì lỗi dòng. Các dòng cùng tên sản phẩm được gom nhóm bất kể vị trí.

Quy ước CSV cho chuỗi bắt đầu bằng dấu nháy đơn hoặc ký tự công thức (`=`, `+`, `-`, `@`, tab, CR): dùng một helper CSV riêng cho tính năng này (không đổi `CsvFormat` đang dùng cho đơn/coupon). Khi xuất CSV, ô bắt đầu bằng `'` hoặc ký tự công thức được thêm một dấu `'` ở đầu; khi đọc CSV, nếu ô bắt đầu bằng `'` thì bỏ đúng một dấu `'`. Quy tắc này đối xứng, giữ nguyên dữ liệu sau vòng xuất rồi nhập lại và không làm lệch file kết quả khi upload lại. Ghi rõ quy ước này trong sheet hướng dẫn của file mẫu.

## Xuất dữ liệu để bổ sung và sửa giá, tồn

Nút **Xuất CSV/XLSX** ở trang Sản phẩm của Admin/Manager, xuất theo bộ lọc đang chọn (mặc định toàn bộ). File xuất dùng đúng các cột của file mẫu, thêm cột `error` khi là file kết quả; mỗi dòng là một biến thể, các trường cấp sản phẩm lặp lại trên mọi dòng của sản phẩm đó. Thứ tự dòng cố định theo sản phẩm rồi biến thể.

- Số xuất dạng chữ số không dấu phân cách: `price`, `extra_price`, `product_price`, `stock`.
- `tech_specs` chuyển từ `TechSpecsJson` (Dictionary<string,string>) về dạng `Tên: Giá trị; ...`. Khi import so sánh theo dictionary đã parse, không so chuỗi JSON thô để tránh báo lệch do thứ tự khóa hay khoảng trắng. JSON lưu trong DB không parse được thì để trống ô này và cảnh báo khi xuất.
- Sản phẩm không có biến thể không có dòng SKU nên không nằm trong file xuất; trang xuất hiển thị rõ số sản phẩm bị bỏ qua.
- XLSX: cột SKU và các cột chữ định dạng text; ô bắt đầu bằng ký tự công thức lưu dưới dạng text có quote-prefix, giá trị gốc giữ nguyên. Đây là định dạng nên dùng khi sửa file rồi upload lại vì không bị Excel đổi SKU số thành số khoa học hay mất số 0 đầu.
- CSV: UTF-8 có BOM, escape theo RFC 4180 kèm quy ước đối xứng ở trên. Cảnh báo trên giao diện rằng mở CSV bằng Excel có thể đổi định dạng SKU toàn chữ số; muốn sửa vòng tròn nên dùng XLSX hoặc mở CSV ở chế độ nhập văn bản.
- File xuất là khung nhập liệu, không phải bản sao lưu đầy đủ: không có ảnh, giá sale, ngày kết thúc sale, thông tin đơn hàng. Upload lại file xuất nguyên trạng phải cho 100% dòng hợp lệ và không đổi dữ liệu (test bắt buộc).
- Trên file xuất: sửa `price`, `extra_price`, `price_type`, `stock`, `color`, `option_name` của SKU đã có hoặc thêm dòng SKU mới được. Sửa `product_name`, `brand`, `category_name`, `description`, `tech_specs`, `product_price` của sản phẩm đã có sẽ bị báo lỗi dòng theo luật khớp sản phẩm; muốn đổi thì vào form Sửa sản phẩm.

## Khớp sản phẩm và upsert

- Chuẩn hóa tên để so khớp: trim, Unicode NFC, không phân biệt hoa thường, so sánh trong bộ nhớ (không dùng `ToLower()` xuống SQLite vì chỉ đúng ASCII).
- SKU tra cứu không phân biệt hoa thường. Nếu DB có nhiều biến thể cùng khớp SKU kiểu này thì lỗi dòng, không tự chọn.
- SKU đã có: phải thuộc đúng sản phẩm; `product_name` truyền vào phải khớp tên sản phẩm đó. Cập nhật biến thể và metadata theo bảng trên.
- SKU chưa có: tìm sản phẩm theo `product_name` đã chuẩn hóa.
  - Không thấy sản phẩm nào: tạo sản phẩm mới cùng biến thể, dùng `product_price` và các cột sản phẩm.
  - Thấy đúng một sản phẩm: gắn biến thể mới vào sản phẩm đó. Nếu file có `brand`/`category_name`/`description`/`tech_specs`/`product_price` khác sản phẩm đang có thì lỗi dòng.
  - Thấy nhiều sản phẩm cùng tên: lỗi dòng "có nhiều sản phẩm trùng tên, cần xử lý tay".
- Không ghi đè trường sản phẩm đã có bằng giá trị khác; muốn đổi thì dùng form Sửa sản phẩm. Đây là chặn ghi nhầm do file.
- Mức tồn import phải qua `StockService.AdjustAsync` và tuân thủ guard Admin hiện có (`ProductsController.cs:519-523`). Với non-Admin, mọi dòng làm tồn khác hiện tại (hoặc khác 0 khi tạo mới) là lỗi dòng.

## Ảnh

Người nhập đặt tên file theo SKU rồi nén ZIP; chọn nhiều file ảnh trực tiếp cũng nhận.

- `{SKU}.jpg` (hoặc `.png`, `.webp`, `.gif`): ảnh chính.
- `{SKU}_gallery_{N}.jpg`, N ≥ 1: ảnh thư viện, xếp theo N tăng dần.
- Khớp tên SKU không phân biệt hoa thường. Entry trong ZIP có đường dẫn thư mục bị từ chối. Trùng tên sau chuẩn hóa hoa thường trong cùng lô là lỗi file. File không khớp SKU hợp lệ nào là cảnh báo, không phải lỗi.
- Chỉ áp dụng ảnh cho sản phẩm/biến thể **tạo mới** trong lượt import. SKU đã có mà gửi kèm ảnh thì ảnh bị bỏ qua kèm cảnh báo; muốn đổi ảnh dùng form Sửa sản phẩm. Không xóa hay thay ảnh cũ bao giờ, nên không có file cũ mồ côi hay nhân đôi gallery khi upload lại.
- Tạo sản phẩm mới: gom ảnh của tất cả SKU mới cùng sản phẩm. Ảnh chính lấy từ file `{SKU}.ext` đầu tiên theo thứ tự dòng; nếu không có ảnh chính nào thì sản phẩm mới bị coi là lỗi dòng (thiếu ảnh chính), vì sản phẩm không có Draft sẽ hiện ngay trên shop. Các file ảnh chính còn lại và ảnh `_gallery_N` của các SKU đó vào `ProductImage` theo thứ tự dòng rồi theo N, `SortOrder` tăng dần.
- Thêm SKU mới vào sản phẩm đã có: nếu sản phẩm chưa có ảnh chính thì ảnh chính đầu tiên được gán vào `Product.ImageUrl`; còn lại thêm vào `ProductImage`. Nếu đã có ảnh chính thì tất cả ảnh mới vào `ProductImage`. Không chặn thiếu ảnh ở trường hợp này vì sản phẩm đã có ảnh.
- Ảnh phải qua kiểm tra magic bytes như `UploadValidator` (tách phần kiểm signature cho stream để dùng chung cho `IFormFile` và entry ZIP), đuôi hợp lệ JPG/PNG/GIF/WebP, tối đa 5MB mỗi file.

## Preview và xác nhận

1. Upload file dữ liệu kèm ảnh. Server kiểm tra kích thước, đọc dữ liệu, validate toàn bộ, đọc/kiểm ảnh, dựng bản kết quả xem trước.
2. Bản xem trước và file tạm được lưu phía server, ngoài `wwwroot`, với mã ngẫu nhiên gắn `userId`, thời hạn 30 phút, dùng một lần; có dọn file hết hạn. Không gửi dữ liệu dòng cho client rồi tin lại khi xác nhận.
3. Preview hiển thị: số dòng tạo mới, cập nhật, lỗi; mỗi lỗi/cảnh báo kèm số dòng trên file (tính cả tiêu đề), SKU, `product_name`, cột và lý do; với dòng tạo mới hiện ảnh chính tìm được và giá thực tế. Cột `error` trong file upload bị bỏ qua.
4. Xác nhận: kiểm tra quyền sở hữu snapshot và antiforgery. Mở transaction `Serializable`, nạp lại dữ liệu DB hiện tại và **validate lại toàn bộ**. Nếu có bất kỳ khác biệt nào so với lúc preview (SKU vừa được tạo/xóa/đổi, sản phẩm/tồn kho/danh mục đổi) thì hủy cả lượt, không ghi gì, báo người dùng upload lại. Nếu không, chỉ ghi các dòng hợp lệ; dòng lỗi bị bỏ qua và nằm trong file kết quả.
5. Bắt riêng lỗi UNIQUE SKU, khóa ngoại danh mục, `DbUpdateConcurrencyException`: rollback, xóa file mới đã lưu, trả thông báo thân thiện, không 500.

## Ghi dữ liệu, tồn kho, audit, cache

- Lưu ảnh của các dòng hợp lệ qua `IFileStorageService` vào thư mục `products` **trước khi mở transaction DB**, ghi nhận danh sách URL mới. Ảnh lưu bằng tên GUID do service sinh; tên entry ZIP chỉ dùng để khớp trong bộ nhớ, không dùng làm đường dẫn. Lỗi lưu ảnh thì xóa các file đã lưu và dừng, chưa mở transaction.
- Trong transaction: thêm/sửa `Product`, `ProductVariant`, ảnh (URL đã có), gọi `StockService.AdjustAsync` cho các biến thể có đổi tồn đúng thứ tự như Edit (tạo variant với `Stock = 0`, `SaveChanges` để có Id, rồi `AdjustAsync` cho tồn ban đầu), `SaveChanges`.
- Ghi một bản ghi audit cho cả lượt import trong cùng transaction qua `_audit.AddLog("Import", "Product", ...)`: tên file, số dòng tạo/cập nhật/lỗi, danh sách SKU tóm tắt.
- Commit xong mới gọi `CatalogSuggestCache.Invalidate(HttpContext)`. Lỗi bất kỳ thì rollback và xóa file mới bằng cơ chế best-effort hiện có (`DeleteFilesBestEffortAsync`). Không xóa file cũ vì bản đầu không thay ảnh.
- Không dùng `TempData` để mang dữ liệu import; không giữ transaction trong lúc đọc file/ghi ảnh.

## Giới hạn và chống lỗi

Các giới hạn đặt thành hằng số dùng chung và cấu hình cả tầng request (Kestrel `MaxRequestBodySize`, `FormOptions`, controller request size, và proxy như nginx nếu có):

| Hạng mục | Giới hạn đề xuất |
|---|---|
| File dữ liệu CSV/XLSX | ≤ 2MB; ≤ 1.000 dòng dữ liệu (không tính tiêu đề); vùng dùng của sheet chỉ đọc trong 1.001 dòng × 30 cột, vượt thì báo lỗi file |
| ZIP ảnh | ≤ 100MB file nén; ≤ 200MB tổng dữ liệu giải nén; ≤ 1.500 entry; mỗi entry ≤ 5MB |
| File ảnh chọn trực tiếp | Mỗi file ≤ 5MB, tổng ≤ 200MB, tổng số file ≤ 1.500 |
| Ảnh mỗi SKU | Tối đa 1 ảnh chính + 20 ảnh thư viện |
| Request upload | Tổng thân request chứa file dữ liệu + ảnh ≤ 105MB, thống nhất ở mọi tầng |

Khi đọc ZIP phải giải nén theo dòng chảy và đếm số byte thực tế, không tin trường `Length` trong central directory; vượt ngưỡng thì ngừng đọc. Trong XLSX: ô công thức trong vùng dữ liệu là lỗi dòng, không thực thi; đọc SKU/cột chữ bằng chuỗi hiển thị để không mất số 0 đầu; kiểm dung lượng file trước khi mở bằng ClosedXML.

Khi đọc CSV/XLSX: không thực thi công thức; áp dụng quy ước bỏ một dấu `'` đầu ô với CSV. Khi ghi file xuất và file kết quả CSV, mọi ô từ dữ liệu người dùng (kể cả cột lỗi) đi qua helper CSV đối xứng của tính năng; nếu xuất XLSX thì lưu text có quote-prefix cho giá trị bắt đầu bằng ký tự công thức, không ghi công thức.

Phân quyền và bảo mật endpoint: mọi action upload/preview/confirm/cancel/tải kết quả đều `[Authorize(Roles = "Admin,Manager")]`, POST có `[ValidateAntiForgeryToken]`; snapshot và file kết quả kiểm tra đúng người tạo; file tạm ngoài `wwwroot`; dọn file tạm khi hủy, hết hạn hoặc dùng xong.

## Luồng người dùng

1. Admin/Manager mở trang Sản phẩm trong Admin, bấm **Tải file mẫu** và điền dữ liệu, hoặc bấm **Xuất CSV/XLSX** để lấy dữ liệu hiện có rồi thêm dòng mới, sửa giá/tồn biến thể.
2. Với sản phẩm hoặc SKU mới, đặt tên ảnh theo SKU, nén ZIP.
3. Upload file dữ liệu và ZIP ảnh.
4. Xem Preview: dòng tạo mới/cập nhật/lỗi, ảnh chính, cảnh báo ảnh thừa hoặc bị bỏ qua.
5. Bấm xác nhận, nút ghi rõ "Ghi N dòng hợp lệ, bỏ qua M dòng lỗi".
6. Tải file kết quả CSV có cột `error` để sửa các dòng lỗi và upload lại.

## Sau này mới làm (có mốc)

- Chuyển ảnh WebP/thumbnail: khi catalog lớn hoặc chuyển sang lưu trữ cloud.
- Draft/Publish: khi người import không còn là Admin/Manager, hoặc cần duyệt nhiều bước.
- Import chạy nền: khi thường xuyên vượt 1.000 dòng hoặc file rất lớn.
- Giá sale trong file: khi cần chạy khuyến mãi hàng loạt, dùng lại `NormalizeAndValidateSale`.
- Cập nhật/thay ảnh bằng file và tách cột thông số chuyên biệt: chỉ khi có nhu cầu thật.
