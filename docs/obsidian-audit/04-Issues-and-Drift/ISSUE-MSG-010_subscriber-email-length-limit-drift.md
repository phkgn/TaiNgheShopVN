---
id: ISSUE-MSG-010
type: issue
severity: Low
status: fixed
fixed_at: 2026-12-18
fixed_commit: 9333385
source_files:
  - TaiNgheVN.Web/Controllers/HomeController.cs
  - TaiNgheVN.Core/Entities/Subscriber.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Infrastructure/Migrations/20260208200952_InitFull.cs
tags:
  - audit/msg
  - audit/issue
  - dimension/cross-layer-contract
  - dimension/data-integrity
---

# ISSUE-MSG-010 — `/Home/Subscribe` cho phép email tới 254 ký tự nhưng model/DB khai báo 200

## Summary
`HomeController.Subscribe` chỉ từ chối email khi `normalized.Length > 254` (RFC 5321), trong khi entity `Subscriber` có `[StringLength(200)]` và `AppDbContext` cấu hình `HasMaxLength(200)`. SQLite không ép độ dài cột `TEXT` nên email 201–254 ký tự hợp lệ theo `MailAddress.TryCreate` vẫn được lưu vào DB vượt khai báo model/schema; validation DataAnnotations của entity cũng không được chạy trong action này.

## Severity rationale
**Low** — hiếm gặp (email >200 ký tự rất hiếm), hậu quả chủ yếu là dữ liệu vượt khai báo schema/UI; không lỗi bảo mật hay làm hỏng luồng hiện tại vì các nơi đọc email (CSV, admin list) vẫn xử lý string dài.

## Evidence
- `TaiNgheVN.Web/Controllers/HomeController.cs:79-82` — `normalized.Length == 0 || normalized.Length > 254` + `MailAddress.TryCreate(...)` [Verified].
- `TaiNgheVN.Core/Entities/Subscriber.cs:9-12` — `[Required] [EmailAddress] [StringLength(200)] public string Email` [Verified].
- `TaiNgheVN.Infrastructure/Data/AppDbContext.cs:202-206` — `e.Property(s => s.Email).IsRequired().HasMaxLength(200); e.HasIndex(s => s.Email).IsUnique();` [Verified].
- `TaiNgheVN.Infrastructure/Migrations/20260208200952_InitFull.cs:114-125` — cột SQLite `Email` `TEXT maxLength: 200` (SQLite không enforce length) [Verified].
- `HomeController.Subscribe` không gọi `ModelState`/validator của `Subscriber`; chỉ tự validate bằng `MailAddress` [Verified].

## Expected vs Actual
- **Expected:** một giới hạn độ dài duy nhất (ví dụ 200) thống nhất giữa controller validation, entity DataAnnotation và DB schema; quá giới hạn → thông báo "Email không hợp lệ." (hoặc cấu hình 254 đồng bộ ở cả entity/DB).
- **Actual:** 200 < length ≤ 254 được chấp nhận và lưu vào DB trong khi model/DB tuyên bố tối đa 200.

## Failure scenario & impact
1. Client POST email dài 220 ký tự (local-part dài + domain hợp lệ theo `MailAddress.TryCreate`) kèm anti-forgery token.
2. `HomeController.Subscribe` chấp nhận, thêm `Subscriber` với `Email` 220 ký tự; EF/SQLite lưu thành công.
3. Nếu sau này chuyển sang SQL Server/Postgres hoặc bật validation EF, insert sẽ fail; UI/admin giả định max 200; CSV/email gửi tới địa chỉ dài hiếm khi hợp lệ thực tế.

## Drift dimension
Cross-layer contract/validation drift (BE validation 254 vs Entity/DB 200) + edge cases.

## Recommended fix
- Chọn một giới hạn chuẩn (khuyến nghị 254 nếu muốn chuẩn email hoặc 200 theo schema hiện tại) và đồng bộ: hằng số dùng chung cho `HomeController`, `[StringLength]`, `HasMaxLength` + migration nếu đổi DB.
- Bổ sung `Validator.TryValidateObject` hoặc data annotation validation cho input Subscribe; thêm test biên 200/201/254.

## Verification steps
1. POST `/Home/Subscribe` với email dài 201 (và 255) ký tự → kiểm tra phản hồi và DB: theo fix phải bị từ chối hoặc được chấp nhận nhất quán với schema.
2. Kiểm tra migration/model snapshot khớp giới hạn mới.
3. Email hợp lệ bình thường vẫn đăng ký được.

## Links
- Source rule: [[BR-MSG-05_newsletter-subscribers]]
- Related: [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]]
- Vault: [[01-System-Design-Map]] · [[00-Audit-Dashboard]]

## Fix Verification
- **Status:** fixed (batch wave 17) · **fix_commit:** `9333385` · **red_commit:** `b7c72d7` · **baseline:** `28b20c1` (branch `fix/subscriber-email`) · **integrator HEAD:** `33939b9`.
- **Root cause:** `HomeController.Subscribe` hardcode max length 254 trong khi `Subscriber` entity `[StringLength(200)]`, EF `HasMaxLength(200)` và migration/snapshot 200; input storefront `maxlength=254`; không có SSOT constant → chuỗi 201–254 lọt vào DB SQLite (provider khác có thể throw) và message/limit lệch nhau.
- **Fix tóm tắt:** thêm `Subscriber.EmailMaxLength=200` SSOT dùng cho entity `[StringLength(EmailMaxLength, ErrorMessage="Email không hợp lệ.")]`, EF `HasMaxLength(Subscriber.EmailMaxLength)`, controller check `normalized.Length > Subscriber.EmailMaxLength`, view `maxlength="@Subscriber.EmailMaxLength"`; giữ normalize Trim+lowercase, MailAddress validation, dedupe case-insensitive + unique index, antiforgery; không cần migration mới (schema đã 200).
- **Files changed (5):** `TaiNgheVN.Core/Entities/Subscriber.cs`, `TaiNgheVN.Infrastructure/Data/AppDbContext.cs`, `TaiNgheVN.Web/Controllers/HomeController.cs`, `TaiNgheVN.Web/Views/Home/Index.cshtml`, `TaiNgheVN.Tests/AuditFix_ISSUE-MSG-010_Tests.cs` (mới).
- **Commands + raw result:**
  - Red `b7c72d7` (chỉ thêm test file) — red proof bởi code inspection: baseline limit 254/entity 200 lệch; HEAD → 6/6 pass (Theory 200/201/254/255 + entity validation + all-layers).
  - Targeted `AuditFix_ISSUE_MSG_010` (worktree, real SQLite `MigrateAsync`) → Total 6, Passed 6, Failed 0, Skipped 0; branch full `dotnet test TaiNgheVN.sln` → Passed 970, Failed 0, Skipped 0, Total 970; `has-pending-model-changes` EXIT 0.
  - Integrator batch wave 17 (seq 770, HEAD `33939b9`): build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:147`), `Passed: 1065, Failed: 0, Skipped: 0, Total: 1065` (+62 từ batch trước); 22 migrations coherent (không đổi); `has-pending-model-changes` EXIT 0; fresh DB migrate 22/22 2 lần ổn định; Web DB 11 applied + 11 pending deploy migrations.
- **Gate confirmations:** prover-med-b PASS (seq 728) · critic-8 PASS (seq 732) · integrator-4 batch wave 17 PASS (seq 770) · coordinator duyệt (seq 771).
- **Residual (non-blocking):** không thêm CHECK/DB constraint (SQLite không enforce length); message lỗi entity/controller dùng chung "Email không hợp lệ."; view test source/controller; subscriber cũ >200 (nếu có từ DB khác) không bị cleanup migration; `Subscriber` max length vẫn phải khớp snapshot (test all-layers bảo vệ).
