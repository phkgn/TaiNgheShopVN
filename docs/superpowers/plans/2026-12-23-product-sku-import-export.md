# Product SKU Import/Export Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a safe CSV/XLSX bulk product import/upsert and export feature in Admin, using the existing product/variant/stock/audit invariants.

**Architecture:** A feature-local service layer under `TaiNgheVN.Web/Services/ProductImport` parses files, validates rows against the live catalog in memory, stages a private server-side preview snapshot, and applies valid rows in one Serializable transaction via existing `StockService.AdjustAsync`, `AuditLogger`, `IFileStorageService` and `CatalogSuggestCache`. Admin `ProductsController` exposes import, preview, confirm, cancel, template and export endpoints and Razor views. No schema migration, no new NuGet package, no storefront behavior change.

**Tech Stack:** ASP.NET Core MVC (.NET 8), EF Core SQLite, ClosedXML 0.102.3 (already referenced), `System.IO.Compression`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-23-upload-products-by-sku-design.md`

## Global Constraints

- No schema/migration changes; no new NuGet packages.
- Do not modify unrelated uncommitted Obsidian docs or storefront behavior.
- Admin/Manager authorize all endpoints; POST actions require `[ValidateAntiForgeryToken]`; snapshots are owner-scoped, one-time, outside `wwwroot`, TTL 30 minutes.
- Stock changes use `StockService.AdjustAsync`; only Admin may change stock; non-Admin stock change is a row error with the existing message wording.
- Existing product metadata cannot be overwritten by import: mismatching values are row errors.
- All limits from the spec are constants: data ≤2MB, ≤1,000 rows, ZIP ≤100MB, uncompressed ≤200MB, ≤1,500 entries, image ≤5MB, 1 main + 20 gallery images per SKU, request ≤105MB.
- CSV uses UTF-8 BOM and symmetric apostrophe escaping; never change `CsvFormat` used by coupons/orders.
- File result/export cells must be formula-injection safe; XLSX formula cells in data rows are row errors.

## Review Focus

- Stale preview: catalog/category/SKU/stock changes between preview and confirm must abort the whole apply with no writes and no orphan uploaded images.
- CSV roundtrip value with leading `'`, `=`, `+`, `-`, `@` must survive export → import exactly once.
- ZIP entry reporting a small `Length` but expanding over limits must be rejected using actual read bytes; path entries and duplicate normalized names rejected.
- Non-Admin import that changes stock must be rejected per-row, while Admin stock changes produce `StockLog` and bump `Product.ConcurrencyStamp`.
- New product missing a main image must be a row error; images for existing SKUs are ignored with a warning, never replacing existing images.

---

### Task 1: File codec, template and export format

**Files:**
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportModels.cs`
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportFileCodec.cs`
- Test: `TaiNgheVN.Tests/ProductImport/ProductImportFileCodecTests.cs`

**Interfaces:**
- Consumes: existing ClosedXML package, `TaiNgheVN.Core.Entities.Product`, `ProductVariant`, `Category`.
- Produces:
  - `ProductImportLimits` constants.
  - `ProductImportColumns` names and ordered header list.
  - `ParsedImportRow(int RowNumber, string? ParseError, string Sku, string ProductName, ...)`.
  - `ProductImportFileCodec.ParseDataFile(Stream, string fileName)` → `ParsedImportFile(IReadOnlyList<ParsedImportRow> Rows, string? FileError)`.
  - `ProductImportFileCodec.ExportProducts(IEnumerable<Product> products, bool xlsx)`; `ExportTemplate(IEnumerable<Category> categories, bool xlsx)`; `BuildResultCsv(...)`.
  - `CsvCellEscape(string?)` / `CsvCellUnescape(string?)` rules tested.

- [ ] Write failing tests for CSV escape/unescape roundtrip (`'abc`, `=SUM`, `+x`, `-x`, `@x`, comma/quote/newline), CSV parsing with quoted commas/newlines and BOM, XLSX header/formula row handling, export/template columns, and result CSV sanitization.
- [ ] Run `dotnet test TaiNgheVN.Tests/TaiNgheVN.Tests.csproj --filter ProductImportFileCodecTests` and confirm failures are due to missing types.
- [ ] Implement codec/models with ClosedXML XLSX reader (formula cell → row error, used range cap, text cell values) and writer (text/quote-prefix safe cells; numeric columns numeric; category sheet in template).
- [ ] Re-run targeted tests to green.

### Task 2: Row validation, product matching and preview planning

**Files:**
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportValidator.cs`
- Test: `TaiNgheVN.Tests/ProductImport/ProductImportValidatorTests.cs`

**Interfaces:**
- Produces `CatalogSnapshot` fingerprint (`SHA256` over categories + products + variants fields) and `ImportValidationResult` with per-row status (`CreateProduct`, `CreateVariant`, `UpdateVariant`, `Error`), errors, warnings, effective prices, and resolved target IDs. `ProductImportValidator.ValidateAsync(IReadOnlyList<ParsedImportRow>, IReadOnlyList<ImageImportEntry>, bool isAdmin, AppDbContext db)`.
- Uses in-memory NFC/OrdinalIgnoreCase matching; duplicate product names/case-insensitive SKUs are errors; rejects metadata differences for existing products; enforces all price/stock/color/option/description/tech-specs/limit rules from spec.

- [ ] Write failing tests: new product with 2 variants grouped, missing product_price/name/color/option/price → errors, base/extra price rules, product metadata mismatch on existing product → error, duplicate SKU in file and ambiguous DB SKU, duplicate product name in DB → error, non-Admin stock error vs Admin allowed, Vietnamese NFC/case matching, missing main image for new product, valid image on existing SKU warning, snapshot fingerprint changes when stock/price/category changes.
- [ ] Run targeted tests and confirm red.
- [ ] Implement validator and planning; re-run green.

### Task 3: Image ZIP/direct handling and snapshot store

**Files:**
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportImageService.cs`
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportPreviewStore.cs`
- Modify: `TaiNgheVN.Web/Services/UploadValidator.cs` (extract stream signature validator, preserve behavior/tests)
- Test: `TaiNgheVN.Tests/ProductImport/ProductImportImageServiceTests.cs`

**Interfaces:**
- `ProductImportImageService.ReadImagesAsync(string snapshotDir, IFormFile? zip, IEnumerable<IFormFile>? direct)` → validated `ImageImportEntry` list (temp file saved under snapshot dir) or file-level `ProductImportFileException`.
- `ProductImportPreviewStore.SaveAsync(snapshot)`, `LoadAsync(token, userId)` (owner + TTL), `Delete(token)`, `SaveImagePath(token, fileName)`. Tokens random 32 hex; dirs under configured private root outside `wwwroot`; cleanup expired.
- Matching entries to SKU: main `{SKU}.ext`, gallery `{SKU}_gallery_N.ext`, case-insensitive, duplicate normalized names rejected, path entries rejected, actual read byte counting (not trusting ZIP Length), magic bytes, size/entry/total limits, per-SKU limits.

- [ ] Write failing tests using real ZIP bytes: valid main/gallery, duplicate normalized names, path traversal, over 5MB fake header/actual, bad magic bytes, unknown SKU warning, existing SKU ignored, expired/other-user snapshot rejection and deletion.
- [ ] Run targeted tests red.
- [ ] Implement image service and preview store; refactor UploadValidator signature helper; re-run targeted plus existing `UploadValidator` tests green.

### Task 4: Apply via existing invariants, stock service, audit and result CSV

**Files:**
- Create: `TaiNgheVN.Web/Services/ProductImport/ProductImportService.cs`
- Test: `TaiNgheVN.Tests/ProductImport/ProductImportServiceTests.cs`

**Interfaces:**
- `ProductImportService.CreatePreviewAsync(...)` parses/validates/images, saves snapshot, returns token.
- `GetPreviewAsync(token, userId)` recomputes validation and refreshes snapshot fingerprint.
- `ConfirmAsync(token, userId, performedBy)` validates owner, re-runs validation inside `Serializable` transaction, aborts if fingerprint changed, saves images via `IFileStorageService` before transaction and cleans up on failure, applies creates/updates, calls `StockService.AdjustAsync`, bumps `Product.ConcurrencyStamp` for any change, stages one `AuditLogger.AddLog("Import","Product",...)`, commits, invalidates `CatalogSuggestCache`, deletes snapshot, returns result CSV bytes and counts.
- `CancelAsync(token, userId)` deletes snapshot.

- [ ] Write failing real-SQLite tests (temp webroot, real `LocalFileStorageService`, `StockService`, `AuditLogger`): create new product + variants + main/gallery image; update price/stock as Admin produces `StockLog`; Manager stock change rejected earlier; metadata mismatch no write; existing images untouched; preview→confirm with DB price/stock change between steps aborts and leaves no DB/file side effects; images saved then DB failure cleaned; audit row exists; cache invalidation callable; roundtrip export→import unchanged yields all valid and no DB changes; result CSV has error rows and is re-uploadable ignoring `error` column.
- [ ] Run tests red.
- [ ] Implement service and re-run targeted/full tests green.

### Task 5: Admin controller, views, upload limits and wiring

**Files:**
- Modify: `TaiNgheVN.Web/Areas/Admin/Controllers/ProductsController.cs`
- Modify: `TaiNgheVN.Web/Areas/Admin/Views/Products/Index.cshtml`
- Create: `TaiNgheVN.Web/Areas/Admin/Views/Products/Import.cshtml`
- Create: `TaiNgheVN.Web/Areas/Admin/Views/Products/ImportPreview.cshtml`
- Create: `TaiNgheVN.Web/Areas/Admin/Views/Products/_ProductImportModel.cshtml` (or view model file under `Areas/Admin/Models`)
- Modify: `TaiNgheVN.Web/Program.cs` (register import services/preview store)
- Test: `TaiNgheVN.Tests/ProductImport/AdminProductImportControllerTests.cs`

**Interfaces:**
- Keep existing `AdminProductsController(AppDbContext db)` constructor for existing tests; add DI constructor for import services.
- Endpoints: `GET Import`, `POST Import` (`[RequestSizeLimit]`, `[RequestFormLimits]`, validates files and renders/redirects preview), `GET Preview(token)`, `GET PreviewImage(token, entryId)`, `POST Confirm(token)`, `POST Cancel(token)`, `GET Export(format, q, categoryId, filter)`, `GET Template(format)`. All `Admin,Manager`, POST antiforgery.
- Admin Index buttons: `Nhập Excel/CSV`, `Xuất CSV`, `Xuất XLSX`, `File mẫu`; note count of products without variants excluded from export.

- [ ] Write failing controller tests: Index has buttons/skip note, Import GET/POST validation errors and success redirect, Preview owner check, Confirm returns CSV file and calls service, Export returns CSV/XLSX with filters and sanitized formula values, Template has DanhMuc sheet, POST requires antiforgery/roles via attributes check, `new AdminProductsController(db)` still works.
- [ ] Run targeted red.
- [ ] Implement controller/views/DI; build; run full test suite; verify no warnings/errors.
- [ ] Commit only feature files on branch `feat/product-sku-import-export` (leave Obsidian changes uncommitted).
