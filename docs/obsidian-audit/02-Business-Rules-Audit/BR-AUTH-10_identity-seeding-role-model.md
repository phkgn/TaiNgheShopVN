---
id: BR-AUTH-10
type: business-rule
severity: Medium
status: audited
source_files:
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/appsettings.json
  - TaiNgheVN.Web/appsettings.Production.json
  - TaiNgheVN.Web/appsettings.Development.json
  - TaiNgheVN.Web/Data/DemoDataSeeder.cs
  - Dockerfile
  - docker-compose.yml
tags:
  - audit/auth
  - audit/auth/identity-seeding
---

# BR-AUTH-10 — Identity seeding, role model & cấu hình bí mật

## Rule statement
Role cố định `Admin/Manager/Customer`; seed admin idempotent và **không** dùng mật khẩu mặc định ngoài Development;
mọi mật khẩu seed phải qua Identity password policy; dữ liệu demo/khách mẫu chỉ seed ở Development; secret
(webhook, MoMo, Google/Facebook, SMTP, JWT key) phải cấu hình qua env/user-secrets, không commit; cấu hình thiếu
phải fail-closed rõ ràng.

## Source of truth
- `Program.cs:541-658` `SeedDataAsync`: roles `:550-557`; migrate role "User"→"Customer" `:560-570`;
  admin seed `:572-600`; demo customer `:602-620`; demo/log/catalog chỉ Development `:624-657`.
- `appsettings.json:16-31` (OAuth trống, Jwt không có Key); `appsettings.Production.json:1-20`;
  `appsettings.Development.json:1-19`; `.gitignore` (`secret/`, `*.db`, `sent-emails/`).

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | Không liên quan | N/A |
| FE | Không liên quan | N/A |
| API | Thiếu `Jwt__Key` → `/api/auth/token` 503 (`AuthApiController.cs:32-33`) nhưng `/api/orders` 500 (`OrdersApiController.cs:12`) | [Verified] → [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]] |
| BE | Admin seed: Development dùng `"Admin@123"` (`Program.cs:577`); non-Dev lấy `Seed:AdminPassword`, thiếu → bỏ qua + log cảnh báo (`:596-599`), không log lỗi nếu `CreateAsync` fail (mật khẩu yếu) — im lặng không có admin. Mật khẩu demo `khach@tainghe.vn` = `"User@123"` chỉ Development (`:602-620`); `DemoDataSeeder.cs:16` `Demo@123` chỉ chạy khi `env.IsDevelopment()` (`Program.cs:653-657`) | [Verified] guard đúng; thiếu log khi seed admin thất bại (quan sát vận hành) |
| DB | `Database.Migrate()` lúc khởi động (`Program.cs:332-345`); seed admin `EmailConfirmed=true` (`:588`) | [Verified] |

## Consistency verdict
**Tạm ổn.** Các guard môi trường đúng (`env.IsDevelopment()`), Production không seed admin nếu thiếu secret,
không commit secret thật: `secret/` chứa 1 file Google client secret JSON nhưng **không track git**
(`git ls-files secret` rỗng, `.gitignore` có `secret/`) [Verified]; `appsettings.Development.json:5-13` chỉ chứa
MoMo sandbox key công khai + `Payment:WebhookSecret` dev-only (`"dev-only-webhook-secret-change-me"`).
Không có credential production nào bị commit.

## Gaps / edge cases
- [Verified] Password policy `RequiredLength=6` + đủ 4 nhóm ký tự (`Program.cs:114-119`) — ngắn hơn khuyến nghị NIST 8+;
  `RegisterViewModel.Password`/`ChangePasswordViewModel` cùng `MinimumLength=6` (khớp client-server).
- [Verified] Nếu `Seed:AdminPassword` yếu/không đạt policy, `CreateAsync` fail và không có log → Production có thể
  khởi động không có Admin (im lặng). Nên log `result.Errors`.
- [Verified] Nếu `ASPNETCORE_ENVIRONMENT` bị đặt nhầm `Development` trên server công khai, sẽ seed admin
  `admin@tainghe.vn / Admin@123` và `khach@tainghe.vn / User@123` + `demo01..`/`Demo@123` — rủi ro cấu hình,
  code đã guard đúng môi trường.
- [Verified] `docker-compose.yml` không set `Jwt__Key`, `Seed__AdminPassword`, `Payment__WebhookSecret`,
  `Authentication__*` → hành vi prod: không admin seed, token API 503, webhook 401 (fail-closed), `/api/orders` 500.
- [Unverified/Assumed] Việc `secret/client_secret_*.json` nằm trong working tree (không commit) vẫn là rủi ro nếu
  ai đó bỏ `.gitignore` hoặc đóng gói cả thư mục; nên xoá/đưa ra ngoài repo.

## Linked issues
- [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]]

## Evidence
- `Program.cs:114-119,541-658`, `appsettings.json:16-31,44-60`, `appsettings.Production.json:1-20`, `appsettings.Development.json:1-19`, `DemoDataSeeder.cs:16,135-173`, `Dockerfile`, `docker-compose.yml`, `.gitignore`, `git ls-files secret` (rỗng).
