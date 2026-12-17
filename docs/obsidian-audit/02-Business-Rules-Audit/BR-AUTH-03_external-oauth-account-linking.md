---
id: BR-AUTH-03
type: business-rule
severity: High
status: audited
source_files:
  - TaiNgheVN.Web/Controllers/AccountController.cs
  - TaiNgheVN.Web/Program.cs
  - TaiNgheVN.Web/Views/Account/_ExternalLogins.cshtml
tags:
  - audit/auth
  - audit/auth/oauth
---

# BR-AUTH-03 — External OAuth (Google/Facebook) & liên kết tài khoản

## Rule statement
Chỉ bật provider khi có đủ credentials; nút đăng nhập mạng xã hội chỉ hiện khi provider được cấu hình.
Liên kết external identity với tài khoản local phải bảo đảm email đã được xác thực, tôn trọng xác thực 2 bước
và không cho phép chiếm tài khoản qua email trùng trước khi xác thực.

## Source of truth
- Đăng ký provider: `TaiNgheVN.Web/Program.cs:269-304` (chỉ `AddGoogle`/`AddFacebook` khi có ClientId/Secret hoặc AppId/Secret).
- Ẩn/hiện nút: `AccountController.cs:45-51` (`LoadExternalProvidersAsync`) → `_ExternalLogins.cshtml:4,30`.
- Callback: `AccountController.cs:137-238`.

## Cross-layer matrix [UI | FE | API | BE | DB]
| Layer | Evidence | Verdict |
| :--- | :--- | :--- |
| UI | `Views/Account/_ExternalLogins.cshtml:4,30` render form POST `ExternalLogin` theo `ViewBag.ExternalProviders`; `Login.cshtml`/`Register.cshtml` gọi partial | [Verified] khớp cấu hình |
| FE | Không có logic; form POST kèm `ValidateAntiForgeryToken` (`_ExternalLogins.cshtml:31`) | [Verified] ổn |
| API | Không có OAuth API mobile (chỉ MVC cookie) | [Verified] |
| BE | `AccountController.cs:118-135` validate provider thuộc scheme đã đăng ký rồi `Challenge`; `:137-238` callback: `ExternalLoginSignInAsync(..., bypassTwoFactor:false)`; fallback tìm theo email → `EmailConfirmed = true` (`:196-200`), `AddLoginAsync` (`:202`), `SignInAsync` trực tiếp (`:231`); redirect dùng `Url.IsLocalUrl` (`:160-161,235-236`) | [Verified] có lỗ hổng: bỏ qua 2FA và auto-link theo email chưa xác thực → [[ISSUE-AUTH-001_external-login-2fa-bypass]], [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] |
| DB | `AspNetUserLogins` gắn provider+key; `EmailConfirmed` bị set true không qua token confirm | [Verified] |

## Consistency verdict
**Chưa ổn.** Luồng đã-liên-kết hoạt động đúng (`bypassTwoFactor:false` → chuyển `LoginWith2fa`), nhưng nhánh
fallback theo email (tài khoản local chưa liên kết) vừa bỏ qua 2FA (High) vừa ép `EmailConfirmed=true`
và tự liên kết (High, pre-account-hijacking). Xem 2 issue đã nêu.

## Gaps / edge cases
- [Verified] `AccountController.cs:142` chèn `remoteError` từ query vào TempData ("Lỗi đăng nhập từ nhà cung cấp: {remoteError}") —
  Razor encode nên không XSS, nhưng cho phép chèn câu thông báo tùy ý từ URL (UI spoofing, thấp).
- [Unverified/Assumed] Facebook có thể trả email chưa xác thực trong một số trường hợp; code không kiểm tra claim
  `email_verified` — làm nặng thêm [[ISSUE-AUTH-002_external-login-silent-link-prehijack]].
- [Verified] `OnRemoteFailure` redirect cố định `/Account/Login?remoteError=google_cancelled` (`Program.cs:279-302`) — an toàn.
- [Verified] Host/scheme link xác thực dựa vào `Site:BaseUrl`; prod cấu hình `https://tainghe.vn` (`appsettings.Production.json:3-5`).

## Linked issues
- [[ISSUE-AUTH-001_external-login-2fa-bypass]]
- [[ISSUE-AUTH-002_external-login-silent-link-prehijack]]

## Evidence
- `AccountController.cs:118-238`, `Program.cs:269-304`, `_ExternalLogins.cshtml:4,30-31`, `appsettings.Production.json:3-7`.
