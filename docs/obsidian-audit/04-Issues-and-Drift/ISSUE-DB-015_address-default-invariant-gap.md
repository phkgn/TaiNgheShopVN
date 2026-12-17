---
id: ISSUE-DB-015
type: issue
severity: Medium
status: open
source_files:
  - TaiNgheVN.Web/Controllers/AddressesController.cs
  - TaiNgheVN.Infrastructure/Data/AppDbContext.cs
  - TaiNgheVN.Web/Views/Addresses/Edit.cshtml
tags:
  - audit/db
  - db/integrity
  - db/address
---

# ISSUE-DB-015 — Invariant "một địa chỉ mặc định/user" không được DB bảo vệ; Edit không thể bỏ mặc định

## Summary
Không có unique filtered index hay transaction khóa cho `UserAddresses.IsDefault` theo `UserId`; logic set/unset nằm rải rác ở Create/Edit/SetDefault/Delete và chạy bằng đọc-rồi-ghi. Concurrent request có thể tạo 2 default hoặc 0 default. Ngoài ra `Edit` chỉ xử lý `addr.IsDefault && !existing.IsDefault`, nên uncheck "Đặt làm địa chỉ mặc định" không có tác dụng.

## Severity rationale
Medium: sai địa chỉ mặc định/checkout autofill; 2 default gây chọn không xác định (`OrderByDescending(IsDefault)` + `FirstOrDefault`); 0 default làm checkout không autofill dù có sổ địa chỉ. Hiện live DB chưa có vi phạm (0 user >1 default) nên chưa gây lỗi dữ liệu đang chạy.

## Evidence
- `AppDbContext.cs:294-302`: `UserAddress` chỉ `HasIndex(a => a.UserId)` (không unique, không filtered `IsDefault`); snapshot `:1261-1309` tương tự — [Verified].
- `AddressesController.cs:34-60` Create: đọc `hasAny` (`:50`), nếu `IsDefault` thì đọc `others` rồi set false từng entity (`:53-57`); SaveChanges `:59` — check-then-act, không transaction/isolation — [Verified].
- `AddressesController.cs:73-95` Edit: `:86` `if (addr.IsDefault && !existing.IsDefault)` → chỉ set true, không có nhánh set false khi `!addr.IsDefault` — [Verified].
- `Views/Addresses/Edit.cshtml`: checkbox `<input asp-for="IsDefault" ...>` label "Đặt làm địa chỉ mặc định" — user uncheck nhưng BE bỏ qua — [Verified].
- `AddressesController.cs:98-106` SetDefault đọc all rồi set `a.IsDefault = a.Id == id`; `:111-123` Delete đọc `wasDefault`, xóa, rồi chọn `FirstOrDefault` (không OrderBy) làm default — [Verified].
- Live DB query: `SELECT UserId, COUNT(*) FROM UserAddresses WHERE IsDefault=1 GROUP BY UserId HAVING COUNT(*)>1` → 0 dòng — [Verified].

## Expected vs Actual
- Expected: DB/transaction đảm bảo tối đa 1 default/user (và ≥1 nếu có địa chỉ); Edit cho phép bỏ default (nếu còn địa chỉ khác thì chọn default mới hoặc chặn rõ ràng).
- Actual: không constraint; race tạo 2 default hoặc xóa default đồng thời để 0 default; uncheck checkbox bị bỏ qua im lặng.

## Failure scenario & impact
1) User mở 2 tab, cả 2 bấm "Thêm địa chỉ" với "mặc định" hoặc SetDefault 2 địa chỉ khác nhau đồng thời: cả hai đọc cùng danh sách `others`, ghi đè; kết quả có thể 2 default. `CheckoutController.Index` lấy `def = addresses.FirstOrDefault(a => a.IsDefault)` sau `OrderByDescending(IsDefault)` → không deterministic địa chỉ giao.
2) User bỏ tick "mặc định" ở địa chỉ đang default rồi Lưu → UI hiển thị vẫn mặc định, gây khó hiểu.

## Drift dimension
Edge cases/data integrity (race, invariant) + Cross-layer contract (UI checkbox vs BE).

## Recommended fix
- Thêm unique filtered index (SQLite hỗ trợ partial index) `CREATE UNIQUE INDEX ... ON UserAddresses(UserId) WHERE IsDefault = 1`; hoặc transaction ngắn + UPDATE atomic (`UPDATE UserAddresses SET IsDefault = CASE WHEN Id=@id THEN 1 ELSE 0 END WHERE UserId=@uid`).
- Sửa `Edit`: nếu `!addr.IsDefault && existing.IsDefault` → tìm default khác hoặc set `existing.IsDefault = false` (và nếu là địa chỉ duy nhất, ép true/không cho bỏ).
- Sửa Delete: chọn default mới deterministic (`OrderBy(Id)`), thực hiện trong cùng transaction.

## Verification steps
1. Test 2 request SetDefault đồng thời (SQLite file 2 connections) → luôn đúng 1 default.
2. Test Edit bỏ tick default trên địa chỉ đang default (khi có địa chỉ khác) → DB còn đúng 1 default và UI phản ánh đúng.
3. Test xóa địa chỉ default → địa chỉ còn lại (nếu có) thành default, không có trường hợp 0 default khi vẫn còn địa chỉ.

## Links
- Source rule: [[BR-DB-10_app-vs-db-constraint-enforcement]]
- Liên quan: —
