---
id: AUDIT-DASHBOARD
type: dashboard
severity: Info
status: audited
source_files:
  - docs/obsidian-audit/01-System-Design-Map.md
  - docs/obsidian-audit/02-Business-Rules-Audit/
  - docs/obsidian-audit/03-Domain-Flows-Audit/
  - docs/obsidian-audit/04-Issues-and-Drift/
tags:
  - audit/dashboard
  - audit/index
  - audit/vault
---

# 00-Audit-Dashboard — Dashboard tổng hợp audit TaiNgheShopVN

> **Trạng thái:** audited · **Ngày:** 2026-12-17 · **Phạm vi:** static code audit + quan sát SQLite hiện có. **Không phải** pen-test hay chạy full runtime test; mức độ khai thác thực tế còn phụ thuộc cấu hình deploy.

## 1. Verdict điều hành

- **Critical: 0/145 — [Verified]** không có file issue nào có severity Critical (đọc frontmatter của cả 145 file). Không có defect nào trong vault được chứng minh là gây mất toàn bộ dữ liệu hoặc sập hệ thống tức thời.
- **Không nên coi là "an toàn":** sau dedupe còn **22 unique High** trên tiền, kho, thanh toán, OAuth/rate-limit. Đây là các defect logic/race có thể gây double refund, double charge, mất tồn kho, chiếm tài khoản, bypass 2FA/rate-limit. Hệ thống ở trạng thái **chưa nên chạy production cho luồng tiền/kho/RMA** khi chưa xử lý P0.
- **Cụm High ưu tiên (evidence nằm trong từng issue):**
  1. **Tiền / hoàn tiền / thanh toán:** [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]], [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]], [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]], [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-001_simulator-noop-callback]].
  2. **Auth / OAuth / rate-limit:** [[ISSUE-AUTH-002_external-login-silent-link-prehijack]], [[ISSUE-AUTH-001_external-login-2fa-bypass]], [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]], [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]].
  3. **Tồn kho / PO / seed:** [[ISSUE-DB-002_stock-dual-source-of-truth-drift]], [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]], [[ISSUE-DB-006_po-complete-race-silent-skip]], [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]], [[ISSUE-DB-001_nondeterministic-seed-migration-churn]], [[ISSUE-RMA-002_create-race-over-request]].
  4. **Catalog / Cart / Email / Chat:** [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]], [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]], [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]], [[ISSUE-MSG-003_production-local-email-fallback-token-pii]], [[ISSUE-MSG-002_account-email-send-unhandled-exception]], [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]].
- **Verdict calibrated:** chất lượng vault tốt (220/220 structural pass, 0 broken wikilink, 0 fabricated claim trong spot-check); chất lượng hệ thống **tạm ổn ở UI/rule hiển thị nhưng hổng nặng ở transaction/idempotency/SSOT tồn kho, thanh toán, RMA, OAuth**. Kết luận là [Verified] ở mức code/static + SQLite snapshot; exploitability thực tế phụ thuộc cấu hình (PaymentSimulator, ForwardedHeaders, MoMo sandbox, email sender ở Production).

## 2. Vault inventory + QA status

| Hạng mục | Số file | Ghi chú |
| :--- | ---: | :--- |
| [[01-System-Design-Map]] | 1 | ARCH-MAP, type architecture-map, severity Info |
| 02-Business-Rules-Audit | 65 | BR-* (type business-rule) |
| 03-Domain-Flows-Audit | 9 | FLOW-* (type domain-flow) |
| 04-Issues-and-Drift | 145 | ISSUE-* (type issue) |
| **Tổng trước dashboard** | **220** | **65 BR + 9 FLOW + 145 ISSUE + 1 ARCH-MAP** |
| 00-Audit-Dashboard.md | +1 | file này |

**QA status:**
- **4 QA verifier độc lập phủ kín 220 file:** qa-platform 71 file (STOCK/DB/MSG), qa-commerce 58 (PRICING/CATALOG/CART), qa-admin-auth 46 (AUTH/ADMIN), qa-flows 45 (FLOW + ORDER/PAYMENT/RMA + ARCH-MAP). Kết quả cuối: **220/220 structural pass**, 0 open defect.
- **0 broken wikilinks.** Trước khi tạo file này, link duy nhất còn chờ là [[00-Audit-Dashboard]] — nay resolve chính file này.
- **Evidence spot-check 60+ claims** (tổng hợp báo cáo QA: 20+ platform, 20+ commerce, 12 admin-auth, 20+ flows) so với source và SQLite live; **0 fabricated**. Các claim đã sửa sau đó được QA re-check.
- **QA fixes đã thực hiện (10):**
  1. BR-DB-05: sửa path snapshot thành TaiNgheVN.Infrastructure/Migrations/AppDbContextModelSnapshot.cs.
  2. BR-PRICING-06 ↔ ISSUE-PRICING-004: bổ sung backlink hai chiều.
  3. BR-CATALOG-03 ↔ ISSUE-CATALOG-008: bổ sung link issue còn thiếu.
  4. BR-CART-02 ↔ ISSUE-CART-010: bổ sung backlink hai chiều.
  5. ISSUE-ADMIN-017: sửa path LocalFileStorageService sang TaiNgheVN.Infrastructure/Services/.
  6. BR-ADMIN-03: bổ sung backlink tới ISSUE-ADMIN-007.
  7. BR-ADMIN-07: sửa claim ForwardedHeaders (Program.cs:51-56 + :387 có UseForwardedHeaders).
  8. FLOW-PAYMENT + ISSUE-PAYMENT (18 file): thay short-ID wikilink bằng exact basename.
  9. ARCH-MAP: sửa 3 evidence (MockPaymentService/PaymentWebhook, checkout không ghi OrderLog, DemoDataSeeder grandTotal không gồm ship).
  10. FLOW-ORDER: chuẩn hóa type: flow → type: domain-flow (cả 9 FLOW nhất quán).

**Data quality notes (verify lại từ file):**
- Severity raw thực tế là **High 25 / Medium 67 / Low 53** (không phải 24/68/53): ISSUE-PAYMENT-005 đã được nâng Medium → High sau QA để khớp cluster ISSUE-ORDER-002 (verify frontmatter; qa-flows re-check seq 63). Con số 24/68/53 là snapshot trước khi align.
- 13/13 ISSUE-STOCK có status **audited** (không phải open) — hợp lệ theo enum nhưng lệch convention các issue khác; không ảnh hưởng nội dung.
- ISSUE-DB-016 frontmatter ghi **Low**, nhưng cluster canonical theo QA dedupe dùng **Medium** (xem §5); dashboard không sửa file issue (chỉ sở hữu dashboard).
- ID/type/filename khớp; BR 65 business-rule, FLOW 9 domain-flow, ISSUE 145 issue, ARCH-MAP 1 architecture-map.

## 3. Ma trận sức khỏe hệ thống

**Raw 145 issue files (frontmatter): Critical 0 · High 25 · Medium 67 · Low 53.**

| Tập | Tổng | Critical | High | Medium | Low |
| :--- | ---: | ---: | ---: | ---: | ---: |
| Raw issue files (145) | 145 | 0 | 25 | 67 | 53 |
| Alias bị gộp (32 file) | 32 | 0 | 3 | 14 | 15 |
| **Unique canonical roots (113)** | **113** | **0** | **22** | **54** | **37** |

*Unique tính theo canonical cluster + severity cao nhất/canonical ở §5; DB-016 tính Medium theo QA dedupe (nếu giữ nguyên file Low: Medium 53 / Low 38). DB-007 ~ STOCK-006 (partial overlap) gộp làm 1 cluster; nếu tách riêng thì 114 unique.*

**Theo domain/area (unique canonical roots):**

| Domain / Area (prefix) | Tổng | High | Med | Low | Key pattern | Representative BR / FLOW |
| :--- | ---: | ---: | ---: | ---: | :--- | :--- |
| **Pricing** (PRICING) | 6 | 0 | 3 | 3 | Phí ship tin province/district client; cart bỏ giảm membership; coupon validate/timezone; rounding; seed drift | [[BR-PRICING-01_order-totals-and-discount-stacking]], [[BR-PRICING-02_shipping-fee-tiers-and-freeship-thresholds]], [[BR-PRICING-06_cart-state-repricing-and-server-authority]], [[FLOW-ORDER-01_checkout-order-finalization]] |
| **Catalog** (CATALOG) | 14 | 2 | 6 | 6 | Thiếu validation server SalePrice/SaleEndDate; variant fixed bỏ qua sale; stock invariant; suggest cache/weight; file side-effect trước commit | [[BR-CATALOG-01_display-price-sale]], [[BR-CATALOG-05_admin-product-write-validation]], [[BR-CATALOG-02_stock-availability]] |
| **Stock / Review** (STOCK) | 7 | 2 | 1 | 4 | Dual stock SSOT; Product.Edit bypass StockLog; PO nhập sai cấp/race; low-stock threshold drift; review validation/race/audit | [[BR-STOCK-01_stock-deduction-and-availability]], [[BR-STOCK-03_purchase-order-import]], [[BR-STOCK-06_review-eligibility-and-submission]], [[FLOW-RMA-02_admin-return-processing]] |
| **Cart / Checkout** (CART) | 9 | 1 | 4 | 4 | Login merge mất giỏ khách; variant conflict; stale session price; address/phone/zone; XFF rate-limit; logout không dọn session | [[BR-CART-01_cart-storage-single-source]], [[BR-CART-02_cart-line-variant-quantity-stock]], [[BR-CART-04_address-book-ownership-and-default]], [[BR-CART-07_checkout-entry-preconditions]] |
| **Order** (ORDER) | 7 | 2 | 1 | 4 | MoMo state race/cancel; idempotency; state machine lặp ở view; timezone CSV; invoice VAT hardcode | [[BR-DB-04_transactional-atomicity-multi-write]], [[FLOW-ORDER-01_checkout-order-finalization]], [[FLOW-ORDER-02_order-status-state-machine]] |
| **Payment** (PAYMENT) | 13 | 3 | 5 | 5 | Không có payment state riêng; nhiều giao dịch MoMo; confirm non-atomic; simulator fake success; không expiry; static session state | [[BR-DB-04_transactional-atomicity-multi-write]], [[FLOW-PAYMENT-01_momo-sandbox-payment]], [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]], [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]] |
| **RMA** (RMA) | 8 | 2 | 6 | 0 | Approve double refund/restock/points; create qty race; preview gross; points clawback im lặng; return không sync order/report; role mismatch | [[BR-STOCK-02_restock-on-cancel-and-return]], [[BR-PRICING-04_membership-points-and-tier-perks]], [[FLOW-RMA-01_return-request-creation]], [[FLOW-RMA-02_admin-return-processing]] |
| **Auth / Security** (AUTH) | 7 | 3 | 2 | 2 | OAuth bypass 2FA & silent link/pre-hijack; XFF vô hiệu rate-limit; JWT không revoke; thiếu step-up; CSP unsafe-inline | [[BR-AUTH-03_external-oauth-account-linking]], [[BR-AUTH-04_two-factor-authentication]], [[BR-AUTH-08_rate-limiting-forwarded-headers]], [[BR-AUTH-01_role-authorization-stealth-admin]] |
| **Admin / Reports** (ADMIN) | 15 | 1 | 10 | 4 | Role update bỏ qua IdentityResult; metric definition drift; report range/PDF truncation; coupon create validation; audit gaps; banner stale cache | [[BR-ADMIN-01_revenue-order-metric-definition]], [[BR-ADMIN-06_user-role-guardrails]], [[BR-ADMIN-07_audit-log-contract]], [[BR-ADMIN-09_admin-list-pagination-and-search]] |
| **DB / Contracts** (DB) | 14 | 3 | 10 | 1 | Stock/PO concurrency; seed/migration churn; FK VariantId thiếu; date UTC; max-length; points/coupon counters; duplicate DB files; test mask drift | [[BR-DB-02_stock-integrity-and-concurrency]], [[BR-DB-03_referential-integrity-and-cascade]], [[BR-DB-04_transactional-atomicity-multi-write]], [[BR-DB-06_datetime-utc-contract]], [[BR-DB-10_app-vs-db-constraint-enforcement]] |
| **Messaging / Chat** (MSG) | 13 | 3 | 6 | 4 | ChatRead xóa unread admin; email exception 500; LocalFileEmail lộ token/PII ở Production; unread không init; SignalR không fallback; history cap | [[BR-MSG-01_chat-room-ownership-and-xss]], [[BR-MSG-02_chat-unread-read-state]], [[BR-MSG-04_email-delivery-and-fallback]], [[BR-MSG-06_chat-message-validation-persistence]] |
| **Architecture** (ARCH-MAP) | 0 | 0 | 0 | 0 | Không có issue file riêng; deviation kiến trúc phân bố trong DB/Contracts, Order/Payment SSOT, legacy paths, tests | [[01-System-Design-Map]], [[BR-DB-01_schema-migration-seed-parity]], [[BR-DB-04_transactional-atomicity-multi-write]] |
| **Tổng unique** | **113** | **22** | **54** | **37** | | |

## 4. Danh sách ưu tiên sửa (deduped, severity → blast radius)

> **Raw vs unique:** 145 raw issue files → **113 unique canonical root** (Critical 0 · High 22 · Medium 54 · Low 37). Các dòng dưới đây là canonical root ở §5; alias không tính lặp.

### 4.1 Toàn bộ unique High (22) — P0

| # | Canonical issue | Domain | Impact 1 dòng |
| ---: | :--- | :--- | :--- |
| 1 | [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] | RMA | Approve thiếu cap lũy kế & atomic guard → 2 admin duyệt đồng thời double refund/restock/points. |
| 2 | [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]] | Payment | Mỗi lần tạo/retry MoMo sinh giao dịch mới, không hủy/truy vết → double-charge không phát hiện. |
| 3 | [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] | Order/Payment | ConfirmMoMo không atomic: ghi đè Cancelled → Confirmed, ghi trùng OrderLog khi IPN/Return/Query đồng thời. |
| 4 | [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]] | Order/Payment | Khách hủy được đơn MoMo Pending; IPN sau bị bỏ qua → tiền bị trừ nhưng đơn Cancelled. |
| 5 | [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] | Payment | Không có payment state/transaction riêng; Order.Status dùng lẫn cho thanh toán và xử lý đơn. |
| 6 | [[ISSUE-PAYMENT-001_simulator-noop-callback]] | Payment | PaymentSimulator dùng được mọi môi trường; callback "thành công" ảo và không đổi trạng thái đơn. |
| 7 | [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] | Auth | OAuth tự liên kết theo email + ép EmailConfirmed=true → pre-account-hijacking. |
| 8 | [[ISSUE-AUTH-001_external-login-2fa-bypass]] | Auth | Đăng nhập Google/Facebook lần đầu bỏ qua 2FA của tài khoản local. |
| 9 | [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] | Auth | Spoof X-Forwarded-For (KnownProxies clear) → vô hiệu hóa toàn bộ rate limiting. |
| 10 | [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]] | Admin | Gán/cập nhật role bỏ qua IdentityResult, không whitelist role, không nguyên tử. |
| 11 | [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]] | Cart | MergeSessionCartIntoDb chạy khi HttpContext.User còn anonymous → giỏ khách bị mất sau đăng nhập. |
| 12 | [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] | DB/Stock | Product.Stock và tổng ProductVariant.Stock là 2 SSOT và đã drift thực tế. |
| 13 | [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] | Stock | Products/Edit ghi đè tồn kho trực tiếp, bỏ StockLog, lost-update với checkout. |
| 14 | [[ISSUE-RMA-002_create-race-over-request]] | RMA | Check-then-insert race tạo ReturnRequest chồng số lượng vượt đã mua. |
| 15 | [[ISSUE-DB-006_po-complete-race-silent-skip]] | DB/Stock | CompletePO không guard trạng thái atomic → nhập kho 2 lần + silent-skip dòng lỗi. |
| 16 | [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]] | Stock | PO "kho chung" cho SP có variant: nhập vào Product.Stock rồi bị sync variant ghi đè → mất hàng nhập. |
| 17 | [[ISSUE-DB-001_nondeterministic-seed-migration-churn]] | DB | Seed HasData không deterministic → migration churn và ghi đè dữ liệu thật. |
| 18 | [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]] | Catalog | Thiếu validation server SalePrice/SaleEndDate → giá âm/0 chảy vào CurrentPrice/Cart. |
| 19 | [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]] | Catalog | Sale bị bỏ qua với variant fixed nhưng Admin filter/seed vẫn coi là đang sale. |
| 20 | [[ISSUE-MSG-003_production-local-email-fallback-token-pii]] | Messaging | LocalFileEmail fallback bật ở Production → ghi token reset/confirm + PII vào wwwroot/sent-emails. |
| 21 | [[ISSUE-MSG-002_account-email-send-unhandled-exception]] | Messaging | SendEmailAsync không try/catch ở Register/ForgotPassword → HTTP 500 sau khi đã tạo user/token. |
| 22 | [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]] | Messaging | ChatRead broadcast từ khách xóa badge chưa đọc của Admin. |

### 4.2 Top Medium systemic clusters (P1)

| Canonical | Pattern | Impact/gợi ý |
| :--- | :--- | :--- |
| [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] | Date-only/local vs UTC (4 alias) | Hết hạn coupon/sale/banner lệch 7 giờ; cần thống nhất UTC hoặc biên ngày VN; display-only related: STOCK-010, ORDER-007, ADMIN-005. |
| [[ISSUE-DB-016_length-limits-not-enforced]] | Max-length không enforce ở server (2 alias + related MSG-010) | SQLite không enforce metadata EF → chuỗi vượt schema lọt DB; cần validate request + CHECK. |
| [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] | AuditLogger shared DbContext + SaveChanges ngoài tx (2 alias) | Audit không atomic; RMA-010 còn rollback-after-commit; lỗi audit gây 500 sau commit. |
| [[ISSUE-ADMIN-014_audit-coverage-gaps]] | Audit coverage gaps (2 alias) | Thiếu AuditLog cho user/coupon/banner/category/review/subscriber. |
| [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] | DemoDataSeeder coherence (3 alias) | Seed đơn/RMA/chat sai invariant (bỏ StockLog, refund gộp, chat không idempotent); DB-018 tách riêng cho counter coupon live. |
| [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] | RemoveConflictingVariant vs multi-variant schema (DB-014) | Xóa biến thể khác cùng SP, mâu thuẫn unique index mới và test multi-variant. |
| [[ISSUE-DB-017_membership-points-lost-update]] | Membership points read-modify-write | Mất cập nhật điểm khi cộng/trừ đồng thời. |
| [[ISSUE-DB-018_coupon-timesused-counter-drift]] | Coupon.TimesUsed counter drift | Không đối soát được với Orders; seed hardcode gây lệch. |
| [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] ~ [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] | Deleted-variant orphan/restock | VariantId không FK; restock cộng nhầm Product.Stock khi variant đã xóa; partial overlap. |
| [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]] | File ảnh trước DB commit (related ADMIN-017) | Rollback để lại file mồ côi/ảnh hỏng. |
| [[ISSUE-DB-010_relative-connection-duplicate-db-drift]] + [[ISSUE-DB-011_tests-ensurecreated-mask-drift]] | Duplicate DB file + test EnsureCreated | Migration/schema drift khó phát hiện; test che khác biệt production. |
| [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]] | Success polling coi Cancelled là paid (ORDER-004 part 1) | UI báo "Thanh toán thành công" cho đơn đã hủy. |
| [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]] | CreatePayment thiếu guard trạng thái | Tạo giao dịch cho đơn không Pending, không lưu phiên MoMo. |
| [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]] | Unpaid Pending không expiry | Giữ kho/coupon vô thời hạn. |
| [[ISSUE-PAYMENT-009_static-session-momo-state]] | Static session MoMo state | Mất state khi restart, lệch đa instance, leak entry. |
| [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] | Shipping zone client-controlled (CART-007) | Province/district chữ tự do → lách phí ship, không lưu zone lên Order. |
| [[ISSUE-ADMIN-010_coupon-create-missing-validation]] | Coupon create thiếu validation (PRICING-002) | MinOrderAmount/MaxUsage âm lọt DB; hạn dùng quá khứ. |
| [[ISSUE-DB-015_address-default-invariant-gap]] | Address default invariant (CART-008) | Không bỏ được mặc định, không transaction/constraint. |
| [[ISSUE-DB-009_orderrepository-getallasync-hiding]] | OrderRepository.GetAllAsync new-hiding (ORDER-006) | Gọi qua interface mất Include/sort; legacy /Orders hỏng. |
| [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] | Delete product thiếu PO guard (DB-008) | FK Restrict ném 500 sau khi file ảnh đã xóa. |
| [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]] | Banner không render + cache stale | Thay đổi admin không có hiệu lực trên storefront. |

## 5. Dedupe clusters (không double-count)

| Canonical [severity] | Alias [severity file] | Pattern / note |
| :--- | :--- | :--- |
| [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] **[High]** | [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]] [Med], [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] [Med] | Stock dual SSOT: Product.Stock vs tổng variant.Stock. |
| [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] **[High]** | [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]] [High] | Product.Edit stock bypass / lost update; concurrency token bị bypass. |
| [[ISSUE-DB-006_po-complete-race-silent-skip]] **[High]** | [[ISSUE-STOCK-003_po-complete-double-import-race]] [Med], [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]] [Low] | CompletePO race double import + silent-skip/false summary. |
| [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] **[High]** | [[ISSUE-DB-004_return-approve-not-idempotent]] [High] | Returns Approve double refund/restock/points. |
| [[ISSUE-RMA-002_create-race-over-request]] **[High]** | [[ISSUE-DB-005_return-create-quantity-race]] [Med] | Returns Create qty race; canonical dùng High theo QA. |
| [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] **[Med]** | [[ISSUE-DB-008_product-delete-po-guard-missing]] [Med] | Product delete thiếu PurchaseOrder guard. |
| [[ISSUE-DB-009_orderrepository-getallasync-hiding]] **[Med]** | [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] [Low] | OrderRepository GetAllAsync new-hiding / legacy Orders controller. |
| [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] **[High]** | [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] [High*], [[ISSUE-DB-019_momo-confirm-non-atomic]] [Med] | MoMo confirm non-atomic overwrite/duplicate log; PAYMENT-005 đã nâng High để align. |
| [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] **[Med]** | [[ISSUE-DB-014_cart-variant-conflict-drift]] [Med] | RemoveConflictingVariant vs multi-variant unique index. |
| [[ISSUE-DB-015_address-default-invariant-gap]] **[Med]** | [[ISSUE-CART-008_address-default-invariant-incomplete]] [Low] | Address default invariant; dùng Med. |
| [[ISSUE-DB-016_length-limits-not-enforced]] **[Med theo dedupe; file ghi Low]** | [[ISSUE-STOCK-007_addreview-comment-length-unbounded]] [Med], [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]] [Low]; related [[ISSUE-MSG-010_subscriber-email-length-limit-drift]] [Low] | Max-length server enforcement; MSG-010 related pattern (không gộp). |
| [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] **[Med]** | [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]] [Med], [[ISSUE-PRICING-003_coupon-expiry-date-timezone]] [Med], [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]] [Med], [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] [Low] | Date-only/local vs UTC umbrella. Display-only related (distinct Low): [[ISSUE-STOCK-010_review-date-timezone-drift]], [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]], [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]]. |
| [[ISSUE-ADMIN-014_audit-coverage-gaps]] **[Med]** | [[ISSUE-STOCK-012_review-moderation-no-auditlog]] [Low], [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]] [Low] | Audit coverage gaps; disjoint controllers, cùng pattern. |
| [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] **[Med]** | [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]] [Low], [[ISSUE-RMA-010_approve-audit-outside-tx]] [Low] | AuditLogger ngoài transaction; call-site duplicates. |
| [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] **[Med]** | [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]] [Low], [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]] [Low], [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] [Low] | DemoDataSeeder coherence. [[ISSUE-DB-018_coupon-timesused-counter-drift]] là live coupon counter drift, tách riêng. |
| [[ISSUE-DB-020_admin-pagination-unclamped-ordering]] **[Low]** | [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] [Low] | AuditLogs pagination clamp; ADMIN-018 còn EntityId search residual unique, giữ distinct trong cùng file. |
| [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] **[Med]** ~ | [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] [Med] | Deleted-variant orphan/restock path, partial overlap; gộp đếm unique (nếu tách: 114). |
| [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] **[Med]** | [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]] [Med] | Client-controlled shipping zone. |
| [[ISSUE-ADMIN-010_coupon-create-missing-validation]] **[Med]** | [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]] [Low] | Coupon create negative bounds; dùng Med. |
| [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] **[High]** | [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]] [Med] | ForwardedHeaders/XFF rate-limit bypass; dùng High. |
| [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]] **[Med]** | [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]] part 1 [Low] | Success polling coi Cancelled là paid. |
| [[ISSUE-PAYMENT-001_simulator-noop-callback]] **[High]** | [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]] part 2 [Low] | PaymentSimulator fake callback / không đổi trạng thái; ORDER-004 spans 2 cluster, chỉ tính 1 alias file. |

**Related-only / không phải duplicate (giữ riêng, có cross-link):**
- [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]] vs [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]]: cùng pattern file/DB ordering nhưng khác endpoint (product image vs banner).
- [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]] / [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] / [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]] là seed cluster (đã gộp dưới DB-013).
- [[ISSUE-AUTH-001_external-login-2fa-bypass]] và [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] là 2 defect OAuth khác nhau dù cùng fallback branch.
- Display-only timezone lows [[ISSUE-STOCK-010_review-date-timezone-drift]], [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]], [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]] distinct; [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]] (server TZ analytics) distinct.
- [[ISSUE-MSG-010_subscriber-email-length-limit-drift]] related pattern max-length, không gộp vào DB-016.

**Ghi chú dedupe (spot-check của dashboard):**
- Mapping trên là QA-verified + dashboard canonical hóa. Kiểm tra 32 file alias: **phần lớn không có wikilink trỏ tới canonical** (chỉ CATALOG-003 → DB-002, PAYMENT-005 → ORDER-002, CATALOG-014 → DB-012 có link trực tiếp); các cặp còn lại khớp theo nội dung/QA. Dashboard không sửa file issue (chỉ sở hữu file này) — nên bổ sung backlink canonical ở lượt sau nếu muốn dedupe sống trong vault.
- Không phát hiện thêm duplicate chắc chắn; các pattern tương tự nhưng khác root/endpoint nên giữ riêng: (1) **silent truncation/cap**: [[ISSUE-ADMIN-009_pdf-export-silent-truncation]] (PDF 40/30/40), [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]] (subscribers 500), [[ISSUE-MSG-009_chat-history-caps-unpaginated]] (chat caps), [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]] (take 500 unordered); (2) **cache invalidation**: [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]] (home banner) vs [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] (suggest cache); (3) max-length: [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] (PlaceOrderJson UserAddress length) related DB-016 pattern nhưng là validation-drift riêng của nhánh JSON.
- ISSUE-DB-016: file issue ghi Low, cluster canonical ghi Med; đề nghị owner STOCK/DB align frontmatter ở lượt sửa sau.

## 6. Vault navigation

### 6.1 Architecture map
- [[01-System-Design-Map]] — kiến trúc thực tế, DI/lifetime, middleware pipeline, deviations.

### 6.2 Domain flows (9)

| Flow | Mô tả |
| :--- | :--- |
| [[FLOW-ORDER-01_checkout-order-finalization]] | Checkout finalization → tạo Order/OrderItem/StockLog/Coupon/Points |
| [[FLOW-ORDER-02_order-status-state-machine]] | Order status state machine (customer + admin + payment) |
| [[FLOW-ORDER-03_order-views-and-api]] | Order views, admin details/index/invoice/export, customer history, API /api/orders |
| [[FLOW-PAYMENT-01_momo-sandbox-payment]] | MoMo Sandbox (create / return / IPN / query) |
| [[FLOW-PAYMENT-02_vietqr-bank-transfer-simulator]] | BankTransfer / VietQR, xác nhận thủ công & PaymentSimulator |
| [[FLOW-PAYMENT-03_cod-online-order-state-effects]] | Tạo đơn & hiệu ứng thanh toán (COD / online) trên kho, coupon, điểm, trạng thái |
| [[FLOW-PAYMENT-04_payment-polling-legacy-gateway]] | Polling trạng thái, idempotency JSON, REST/API & legacy Mock/PaymentWebhook |
| [[FLOW-RMA-01_return-request-creation]] | Khách tạo yêu cầu đổi trả (ReturnRequest) |
| [[FLOW-RMA-02_admin-return-processing]] | Admin xử lý đổi trả, hoàn tiền, hoàn kho & thu hồi điểm |


### 6.3 Business rules (65, theo area)


**Admin / Reports (11)**
- [[BR-ADMIN-01_revenue-order-metric-definition]]
- [[BR-ADMIN-02_customer-conversion-metric]]
- [[BR-ADMIN-03_report-export-integrity]]
- [[BR-ADMIN-04_coupon-admin-validation]]
- [[BR-ADMIN-05_coupon-expiry-semantics]]
- [[BR-ADMIN-06_user-role-guardrails]]
- [[BR-ADMIN-07_audit-log-contract]]
- [[BR-ADMIN-08_banner-management-and-display]]
- [[BR-ADMIN-09_admin-list-pagination-and-search]]
- [[BR-ADMIN-10_admin-authorization-and-csrf]]
- [[BR-ADMIN-11_category-delete-guard]]

**Auth / Security (10)**
- [[BR-AUTH-01_role-authorization-stealth-admin]]
- [[BR-AUTH-02_ownership-idor-guards]]
- [[BR-AUTH-03_external-oauth-account-linking]]
- [[BR-AUTH-04_two-factor-authentication]]
- [[BR-AUTH-05_password-reset-email-confirm]]
- [[BR-AUTH-06_jwt-mobile-api-auth]]
- [[BR-AUTH-07_csrf-antiforgery-open-redirect]]
- [[BR-AUTH-08_rate-limiting-forwarded-headers]]
- [[BR-AUTH-09_security-headers-csp-xss]]
- [[BR-AUTH-10_identity-seeding-role-model]]

**Cart / Checkout (8)**
- [[BR-CART-01_cart-storage-single-source]]
- [[BR-CART-02_cart-line-variant-quantity-stock]]
- [[BR-CART-03_login-cart-merge-and-session-lifecycle]]
- [[BR-CART-04_address-book-ownership-and-default]]
- [[BR-CART-05_address-phone-and-field-validation]]
- [[BR-CART-06_vn-locations-data-and-shipping-zone]]
- [[BR-CART-07_checkout-entry-preconditions]]
- [[BR-CART-08_checkout-request-validation-and-abuse-guards]]

**Catalog (7)**
- [[BR-CATALOG-01_display-price-sale]]
- [[BR-CATALOG-02_stock-availability]]
- [[BR-CATALOG-03_catalog-search-filter-pagination]]
- [[BR-CATALOG-04_semantic-suggest-live-search]]
- [[BR-CATALOG-05_admin-product-write-validation]]
- [[BR-CATALOG-06_wishlist-compare-ownership]]
- [[BR-CATALOG-07_product-detail-variant-display]]

**DB / Contracts (10)**
- [[BR-DB-01_schema-migration-seed-parity]]
- [[BR-DB-02_stock-integrity-and-concurrency]]
- [[BR-DB-03_referential-integrity-and-cascade]]
- [[BR-DB-04_transactional-atomicity-multi-write]]
- [[BR-DB-05_money-enum-json-persistence]]
- [[BR-DB-06_datetime-utc-contract]]
- [[BR-DB-07_denormalized-counters-consistency]]
- [[BR-DB-08_demo-seed-coherence]]
- [[BR-DB-09_query-pagination-ordering]]
- [[BR-DB-10_app-vs-db-constraint-enforcement]]

**Messaging / Chat (6)**
- [[BR-MSG-01_chat-room-ownership-and-xss]]
- [[BR-MSG-02_chat-unread-read-state]]
- [[BR-MSG-03_admin-realtime-notifications]]
- [[BR-MSG-04_email-delivery-and-fallback]]
- [[BR-MSG-05_newsletter-subscribers]]
- [[BR-MSG-06_chat-message-validation-persistence]]

**Pricing (6)**
- [[BR-PRICING-01_order-totals-and-discount-stacking]]
- [[BR-PRICING-02_shipping-fee-tiers-and-freeship-thresholds]]
- [[BR-PRICING-03_coupon-validity-limits-and-usage-lifecycle]]
- [[BR-PRICING-04_membership-points-and-tier-perks]]
- [[BR-PRICING-05_currency-rounding-tax-and-reporting-interface]]
- [[BR-PRICING-06_cart-state-repricing-and-server-authority]]

**Stock / Review (7)**
- [[BR-STOCK-01_stock-deduction-and-availability]]
- [[BR-STOCK-02_restock-on-cancel-and-return]]
- [[BR-STOCK-03_purchase-order-import]]
- [[BR-STOCK-04_manual-stock-adjustment]]
- [[BR-STOCK-05_low-stock-alert-threshold]]
- [[BR-STOCK-06_review-eligibility-and-submission]]
- [[BR-STOCK-07_review-moderation-and-visibility]]


### 6.4 Issue index (145, theo area — canonical / alias)

*Sev = severity trong frontmatter file. DB-016 ghi Low* (cluster canonical dùng Med, xem §5).*


#### Admin / Reports — 18 file (15 canonical + 3 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]] | Medium | — |
| [[ISSUE-ADMIN-002_best-seller-gross-revenue-vs-net]] | Low | — |
| [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]] | Medium | — |
| [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]] | Medium | — |
| [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]] | Low | — |
| [[ISSUE-ADMIN-006_debt-report-includes-prepaid-pending]] | Medium | — |
| [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]] | Low | — |
| [[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]] | Medium | — |
| [[ISSUE-ADMIN-009_pdf-export-silent-truncation]] | Medium | — |
| [[ISSUE-ADMIN-010_coupon-create-missing-validation]] | Medium | canonical (cluster) |
| [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]] | Medium | alias → [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] |
| [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]] | High | — |
| [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] | Medium | canonical (cluster) |
| [[ISSUE-ADMIN-014_audit-coverage-gaps]] | Medium | canonical (cluster) |
| [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]] | Medium | — |
| [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] | Low | alias → [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] |
| [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]] | Low | — |
| [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] | Low | alias (pagination clamp) → [[ISSUE-DB-020_admin-pagination-unclamped-ordering]]; **EntityId search residual unique** |

#### Auth / Security — 7 file (7 canonical + 0 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-AUTH-001_external-login-2fa-bypass]] | High | — |
| [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] | High | — |
| [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] | High | canonical (cluster) |
| [[ISSUE-AUTH-004_jwt-no-revocation]] | Medium | — |
| [[ISSUE-AUTH-005_2fa-enrollment-recovery-no-reauth]] | Medium | — |
| [[ISSUE-AUTH-006_csp-unsafe-inline]] | Low | — |
| [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]] | Low | — |

#### Cart / Checkout — 12 file (9 canonical + 3 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]] | High | — |
| [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]] | Medium | — |
| [[ISSUE-CART-003_merge-ignores-stock-cap]] | Low | — |
| [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] | Medium | canonical (cluster) |
| [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]] | Medium | — |
| [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]] | Medium | — |
| [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]] | Medium | alias → [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] |
| [[ISSUE-CART-008_address-default-invariant-incomplete]] | Low | alias → [[ISSUE-DB-015_address-default-invariant-gap]] |
| [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]] | Medium | alias → [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] |
| [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] | Low | — |
| [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]] | Low | — |
| [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]] | Low | — |

#### Catalog — 16 file (14 canonical + 2 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]] | High | — |
| [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]] | High | — |
| [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] | Medium | alias → [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] |
| [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]] | Medium | — |
| [[ISSUE-CATALOG-005_semantic-suggest-token-weight-collapsed]] | Medium | — |
| [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]] | Low | — |
| [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]] | Medium | — |
| [[ISSUE-CATALOG-008_live-search-min-length-drift]] | Low | — |
| [[ISSUE-CATALOG-009_sort-sale-case-sensitivity-count-drift]] | Medium | — |
| [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] | Medium | canonical (cluster) |
| [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]] | Medium | — |
| [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]] | Low | — |
| [[ISSUE-CATALOG-013_wishlist-toggle-race-unique-violation]] | Low | — |
| [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]] | Medium | alias → [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] |
| [[ISSUE-CATALOG-015_product-invalid-categoryid-fk-500]] | Low | — |
| [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] | Low | — |

#### DB / Contracts — 20 file (14 canonical + 6 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-DB-001_nondeterministic-seed-migration-churn]] | High | — |
| [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] | High | canonical (cluster) |
| [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]] | High | alias → [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] |
| [[ISSUE-DB-004_return-approve-not-idempotent]] | High | alias → [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] |
| [[ISSUE-DB-005_return-create-quantity-race]] | Medium | alias → [[ISSUE-RMA-002_create-race-over-request]] |
| [[ISSUE-DB-006_po-complete-race-silent-skip]] | High | canonical (cluster) |
| [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] | Medium | canonical ~ [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] (partial overlap) |
| [[ISSUE-DB-008_product-delete-po-guard-missing]] | Medium | alias → [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] |
| [[ISSUE-DB-009_orderrepository-getallasync-hiding]] | Medium | canonical (cluster) |
| [[ISSUE-DB-010_relative-connection-duplicate-db-drift]] | Medium | — |
| [[ISSUE-DB-011_tests-ensurecreated-mask-drift]] | Medium | — |
| [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] | Medium | canonical (cluster) |
| [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] | Medium | canonical (cluster) |
| [[ISSUE-DB-014_cart-variant-conflict-drift]] | Medium | alias → [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] |
| [[ISSUE-DB-015_address-default-invariant-gap]] | Medium | canonical (cluster) |
| [[ISSUE-DB-016_length-limits-not-enforced]] | Low* | canonical (cluster) |
| [[ISSUE-DB-017_membership-points-lost-update]] | Medium | — |
| [[ISSUE-DB-018_coupon-timesused-counter-drift]] | Medium | — |
| [[ISSUE-DB-019_momo-confirm-non-atomic]] | Medium | alias → [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] |
| [[ISSUE-DB-020_admin-pagination-unclamped-ordering]] | Low | canonical (cluster) |

#### Messaging / Chat — 15 file (13 canonical + 2 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]] | High | — |
| [[ISSUE-MSG-002_account-email-send-unhandled-exception]] | High | — |
| [[ISSUE-MSG-003_production-local-email-fallback-token-pii]] | High | — |
| [[ISSUE-MSG-004_customer-chat-unread-not-initialized]] | Medium | — |
| [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]] | Medium | — |
| [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]] | Medium | — |
| [[ISSUE-MSG-007_adminhub-no-polling-fallback]] | Medium | — |
| [[ISSUE-MSG-008_admin-chat-markread-signalr-only]] | Medium | — |
| [[ISSUE-MSG-009_chat-history-caps-unpaginated]] | Medium | — |
| [[ISSUE-MSG-010_subscriber-email-length-limit-drift]] | Low | — |
| [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]] | Low | — |
| [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] | Low | alias → [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] |
| [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]] | Low | alias → [[ISSUE-ADMIN-014_audit-coverage-gaps]] |
| [[ISSUE-MSG-014_signalr-group-names-hardcoded]] | Low | — |
| [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]] | Low | — |

#### Order — 10 file (7 canonical + 3 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]] | High | — |
| [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] | High | canonical (cluster) |
| [[ISSUE-ORDER-003_placeorder-idempotency-unreachable-after-success]] | Medium | — |
| [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]] | Low | alias (2 phần) → [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]] + [[ISSUE-PAYMENT-001_simulator-noop-callback]] |
| [[ISSUE-ORDER-005_state-machine-duplicated-in-views]] | Low | — |
| [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] | Low | alias → [[ISSUE-DB-009_orderrepository-getallasync-hiding]] |
| [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]] | Low | — |
| [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]] | Low | — |
| [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]] | Low | — |
| [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]] | Low | alias → [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] |

#### Payment — 14 file (13 canonical + 1 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-PAYMENT-001_simulator-noop-callback]] | High | — |
| [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] | High | — |
| [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]] | High | — |
| [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]] | Medium | — |
| [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] | High | alias → [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] |
| [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]] | Medium | canonical (cluster) |
| [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]] | Medium | — |
| [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]] | Medium | — |
| [[ISSUE-PAYMENT-009_static-session-momo-state]] | Medium | — |
| [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]] | Low | — |
| [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]] | Low | — |
| [[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]] | Low | — |
| [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]] | Low | — |
| [[ISSUE-PAYMENT-014_momo-return-unconditional-success]] | Low | — |

#### Pricing — 9 file (6 canonical + 3 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] | Medium | canonical (cluster) |
| [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]] | Low | alias → [[ISSUE-ADMIN-010_coupon-create-missing-validation]] |
| [[ISSUE-PRICING-003_coupon-expiry-date-timezone]] | Medium | alias → [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] |
| [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]] | Low | alias → [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] |
| [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]] | Low | — |
| [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]] | Low | — |
| [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]] | Medium | — |
| [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]] | Low | — |
| [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]] | Medium | — |

#### RMA — 11 file (8 canonical + 3 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] | High | canonical (cluster) |
| [[ISSUE-RMA-002_create-race-over-request]] | High | canonical (cluster) |
| [[ISSUE-RMA-003_ui-return-button-orderdate-drift]] | Medium | — |
| [[ISSUE-RMA-004_admin-refund-preview-gross-drift]] | Medium | — |
| [[ISSUE-RMA-005_manager-complete-role-mismatch]] | Medium | — |
| [[ISSUE-RMA-006_points-clawback-silent-cap]] | Medium | — |
| [[ISSUE-RMA-007_return-not-synced-order-reports]] | Medium | — |
| [[ISSUE-RMA-008_form-prior-qty-silent-clamp]] | Medium | — |
| [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]] | Low | alias → [[ISSUE-DB-016_length-limits-not-enforced]] |
| [[ISSUE-RMA-010_approve-audit-outside-tx]] | Low | alias → [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] |
| [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]] | Low | alias → [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] |

#### Stock / Review — 13 file (7 canonical + 6 alias)

| Issue | Sev | Dedupe |
| :--- | :--- | :--- |
| [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]] | Medium | alias → [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] |
| [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]] | High | — |
| [[ISSUE-STOCK-003_po-complete-double-import-race]] | Medium | alias → [[ISSUE-DB-006_po-complete-race-silent-skip]] |
| [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] | High | canonical (cluster) |
| [[ISSUE-STOCK-005_low-stock-threshold-scope-drift]] | Medium | — |
| [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] | Medium | alias (partial overlap) → [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] |
| [[ISSUE-STOCK-007_addreview-comment-length-unbounded]] | Medium | alias → [[ISSUE-DB-016_length-limits-not-enforced]] |
| [[ISSUE-STOCK-008_addreview-duplicate-race-500]] | Low | — |
| [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]] | Low | — |
| [[ISSUE-STOCK-010_review-date-timezone-drift]] | Low | — |
| [[ISSUE-STOCK-011_adjust-silent-noop-false-success]] | Low | — |
| [[ISSUE-STOCK-012_review-moderation-no-auditlog]] | Low | alias → [[ISSUE-ADMIN-014_audit-coverage-gaps]] |
| [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]] | Low | alias → [[ISSUE-DB-006_po-complete-race-silent-skip]] |


## 7. Ưu tiên hành động & lộ trình

### P0 — High (security / money / inventory / OAuth / rate-limit)
- **Payment & RMA (tiền):** [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]], [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]], [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]], [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]], [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]], [[ISSUE-PAYMENT-001_simulator-noop-callback]], [[ISSUE-RMA-002_create-race-over-request]]. Hướng: tách payment state/transaction; unique constraint idempotency; transaction + conditional update (rowversion/ExecuteUpdate WHERE status=Pending); disable PaymentSimulator ngoài Development; cap lũy kế refund và unique constraint cho return request.
- **Auth/Admin:** [[ISSUE-AUTH-002_external-login-silent-link-prehijack]], [[ISSUE-AUTH-001_external-login-2fa-bypass]], [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]], [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]]. Hướng: OAuth không auto-link theo email, không ép EmailConfirmed; enforce 2FA cho external login; cấu hình KnownProxies/KnownNetworks cho ForwardedHeaders; whitelist role + kiểm tra IdentityResult + transaction.
- **Inventory/DB:** [[ISSUE-DB-002_stock-dual-source-of-truth-drift]], [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]], [[ISSUE-DB-006_po-complete-race-silent-skip]], [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]], [[ISSUE-DB-001_nondeterministic-seed-migration-churn]]. Hướng: một SSOT tồn kho (variant hoặc product, có reconcile); mọi write qua StockService + StockLog + transaction; CompletePO idempotent; seed deterministic (không HasData mutable/random).
- **Catalog/Cart/Messaging:** [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]], [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]], [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]], [[ISSUE-MSG-003_production-local-email-fallback-token-pii]], [[ISSUE-MSG-002_account-email-send-unhandled-exception]], [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]]. Hướng: validate server giá sale & variant fixed; merge cart sau khi identity đã có; tắt LocalFileEmail ở Production; bọc try/catch gửi mail; chỉ broadcast read cho đúng người/room.

### P1 — Medium (integrity / transaction / contract)
- Timezone umbrella [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] (date-only coupon/sale/banner → biên ngày VN hoặc UTC tường minh).
- Max-length server enforcement [[ISSUE-DB-016_length-limits-not-enforced]] (validate request + DB CHECK/trigger vì SQLite không enforce EF metadata).
- Audit atomicity/coverage [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]], [[ISSUE-ADMIN-014_audit-coverage-gaps]].
- Seeder/counter/migration/test: [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]], [[ISSUE-DB-017_membership-points-lost-update]], [[ISSUE-DB-018_coupon-timesused-counter-drift]], [[ISSUE-DB-010_relative-connection-duplicate-db-drift]], [[ISSUE-DB-011_tests-ensurecreated-mask-drift]].
- Cart/Pricing/DB invariant: [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]], [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]], [[ISSUE-ADMIN-010_coupon-create-missing-validation]], [[ISSUE-DB-015_address-default-invariant-gap]], [[ISSUE-DB-007_variantid-no-fk-orphan-refs]], [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]].
- Payment gaps: [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]], [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]], [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]], [[ISSUE-PAYMENT-009_static-session-momo-state]]; catalog/admin/order: [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]], [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]], [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]], [[ISSUE-DB-009_orderrepository-getallasync-hiding]].

### P2 — Low (timezone/UI/audit)
- Timezone hiển thị: [[ISSUE-STOCK-010_review-date-timezone-drift]], [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]], [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]], [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]].
- Security/header low: [[ISSUE-AUTH-006_csp-unsafe-inline]], [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]]; pagination/sort/truncation: [[ISSUE-DB-020_admin-pagination-unclamped-ordering]], [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] (EntityId search), [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]], [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]].
- UI/validation/audit low còn lại: [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]], [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]], [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]], [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]], [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]], [[ISSUE-ORDER-005_state-machine-duplicated-in-views]], [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]], [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]], [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]], [[ISSUE-ADMIN-002_best-seller-gross-revenue-vs-net]], [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]], [[ISSUE-MSG-014_signalr-group-names-hardcoded]] và các Low khác trong §6.4.

### Verification approach
- **Concurrency tests** trên SQLite thật + migrations (không dùng EnsureCreated): chạy song song Approve RMA, CompletePO, ConfirmMoMo (IPN/Return/Query), Products/Edit vs checkout; assert StockLog, invariant Product.Stock == sum(variant.Stock), không double refund/charge/log.
- **HTTP/security tests:** OAuth callback (first login + email trùng local account), 2FA external login, spoof X-Forwarded-For với KnownProxies, role update IdentityResult/whitelist, PaymentSimulator bị chặn ở Production.
- **Boundary tests:** timezone 00:00–07:00 VN cho coupon/sale/banner/CSV; max-length; coupon âm; variant fixed sale; shipping zone giả.
- **Vault checks:** mọi wikilink trong dashboard đã resolve; YAML parse hợp lệ; count khớp file thực tế (220 audit files + dashboard).

### Scope limits
- Đây là **static code audit + quan sát SQLite hiện có**, không phải pen-test, không phải full runtime/E2E test; chưa chạy exploit thực tế trên staging.
- Một số finding phụ thuộc cấu hình deploy (PaymentSimulator bật/tắt theo môi trường, ForwardedHeaders/reverse proxy, OAuth credentials, MoMo sandbox/IPN, email sender Production) — cần verify lại trên staging trước khi đóng.
- Severity/dedupe phản ánh file audit hiện tại; việc sửa code chưa được thực hiện trong scope dashboard.

## 8. Fix progress (remediation waves)

> Cập nhật sau **batch wave 33 (follow-up CATALOG-004) FINAL** (integrator-4 PASS seq 1149, HEAD `adf3f94`). Chỉ tính các issue đã được coordinator xác nhận đủ 3 gate: prover PASS + critic PASS + integrator PASS. Không suy diễn fixed cho issue chưa có xác nhận.

**Integrator batch wave 33 FINAL (seq 1149, HEAD `adf3f94`):** LIVE follow-up rework ISSUE-CATALOG-004 (critic-8 reject seq 1120 whitespace cache poisoning → rework → prover recheck seq 1144 + critic-8 recheck seq 1147) — `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`); `dotnet test TaiNgheVN.sln` → **1518/1518 passed**, 0 failed, 0 skipped (+8 follow-up CATALOG-004 cases từ 1510); **26 migrations** coherent (không đổi; last `20261218222340_AddOrderTransferNotifiedAtUtc`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 26/26 EXIT 0, lần 2 no-op, downgrade to `20261218163346_AddOrderShippingZoneSnapshot`, re-up clean; Web DB **11 applied + 15 pending** deploy migrations. **Integrator batch wave 32 FINAL (seq 1069, HEAD `0022f7d`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1510/1510 passed**, 0 failed, 0 skipped (+22 so với batch 31: 22 PAYMENT-013 tests); **26 migrations** coherent (không đổi; last `20261218222340_AddOrderTransferNotifiedAtUtc`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 26/26 EXIT 0, lần 2 no-op, downgrade to `20261218163346_AddOrderShippingZoneSnapshot`, re-up clean; Web DB **11 applied + 15 pending** deploy migrations. **Integrator batch wave 31 (seq 1059, HEAD `2f94e63`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1488/1488 passed**, 0 failed, 0 skipped (+5 so với batch 30: 5 PAYMENT-012 tests); **26 migrations** coherent incl `20261218222340_AddOrderTransferNotifiedAtUtc` (`Orders.TransferNotifiedAtUtc` nullable + backfill); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 26/26 EXIT 0, lần 2 no-op, downgrade to `20261218163346_AddOrderShippingZoneSnapshot`, re-up clean; Web DB **11 applied + 15 pending** deploy migrations. **Integrator batch wave 30 (seq 1047, HEAD `5c4f740`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1483/1483 passed**, 0 failed, 0 skipped (+7 so với batch 29: 7 PAYMENT-011 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 29 (seq 1035, HEAD `242ccdc`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1476/1476 passed**, 0 failed, 0 skipped (+10 so với batch 28: 10 PAYMENT-010 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 28 (seq 1022, HEAD `7197d90`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1466/1466 passed**, 0 failed, 0 skipped (+29 so với batch 27: 29 CART-011 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 27 (seq 1013, HEAD `5546e5d`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1437/1437 passed**, 0 failed, 0 skipped (+31 so với batch 26: 4 PRICING-006 + 27 CART-010); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 26 (seq 993, HEAD `a252a46`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1406/1406 passed**, 0 failed, 0 skipped (+10 so với batch 25: 10 MSG-014 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 25 (seq 978, HEAD `df682c6`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1396/1396 passed**, 0 failed, 0 skipped (+9 so với batch 24: 9 ORDER-008 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 24 (seq 963, HEAD `f354e86`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1387/1387 passed**, 0 failed, 0 skipped (+22 so với batch 23: 5 CART-003 + 8 ORDER-007 verification + 9 PAYMENT-014); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 23 (seq 942, HEAD `d3ca73b`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1365/1365 passed**, 0 failed, 0 skipped (+8 so với batch 22: 8 PRICING-008 tests); **25 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 25/25 EXIT 0, lần 2 no-op; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 22 (seq 925, HEAD `5b9c6b8`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1357/1357 passed**, 0 failed, 0 skipped (+59 so với batch 21: 59 PRICING-001 tests); **25 migrations** coherent incl `20261218163346_AddOrderShippingZoneSnapshot` (`Orders` 4 nullable shipping snapshot columns); `has-pending-model-changes` EXIT 0; fresh temp DB migrate1 25/25, migrate2 no-op, downgrade tới `20261218152724_AddOrderPaymentExpiresAtUtc`, re-up clean; Web DB **11 applied + 14 pending** deploy migrations. **Integrator batch wave 21 (seq 896, HEAD `740141f`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148`, non-blocking); `dotnet test TaiNgheVN.sln` → **1298/1298 passed**, 0 failed, 0 skipped (+24 so với batch 20: 6 STOCK-008 + 8 STOCK-009 + 10 PAYMENT-007); **24 migrations** coherent incl `20261218152724_AddOrderPaymentExpiresAtUtc` (`Orders.PaymentExpiresAtUtc` nullable + index `(Status, PaymentExpiresAtUtc)`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate1 24/24, migrate2 no-op, downgrade tới `20261218121817_AddChatMessageUserForeignKeys`, re-up clean; Web DB **11 applied + 13 pending** deploy migrations. **Integrator batch wave 20 (seq 862, HEAD `d371f6e`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning `Views/Products/Edit.cshtml:148` — line shift từ 147 do thêm validation span, non-blocking); `dotnet test TaiNgheVN.sln` → **1274/1274 passed**, 0 failed, 0 skipped (+51 so với batch 19: 12 PRICING-007 + 10 CATALOG-015 + 29 PRICING-009); **23 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 23/23 EXIT 0, lần 2 no-op; Web DB **11 applied + 12 pending** deploy migrations. **Integrator batch wave 19 (seq 837, HEAD `5cedb7b`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **1223/1223 passed**, 0 failed, 0 skipped (+103 so với batch 18: 12 DB-012 + 48 DB-016 + 15 STOCK-011 + 6 DB-018 + 6 STOCK-010 + 16 PAYMENT-009; không transient flake); **23 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 23/23 EXIT 0, lần 2 no-op; Web DB **11 applied + 12 pending** deploy migrations. **Integrator batch wave 18 (seq 791, HEAD `d9229ad`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **1120/1120 passed**, 0 failed, 0 skipped (+55 so với batch 17: 10 MSG-011 + 34 CART-006 + 11 CATALOG-014 partial); **23 migrations** coherent incl `20261218121817_AddChatMessageUserForeignKeys`; `has-pending-model-changes` EXIT 0; fresh temp DB migrate 23/23 EXIT 0, no-op, down tới `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`, re-up clean; Web DB **11 applied + 12 pending** deploy migrations. *Transient flake note:* run #1 báo 4 test fail (`AuditFix_ISSUE_DB_015_Tests.Delete_DefaultAddress_ReassignsSmallestRemainingId`, `AuditFix_ISSUE_STOCK_004_Tests.Edit_ManagerPlainProductStockChange_IsRejected`, `AuditFix_ISSUE_DB_006_Tests.CompletePO_PoWithNoItems_IsRejected_NoStockChange_PoStaysDraft`, `AuditFix_ISSUE_PAYMENT_002_Tests.Migration_AddsPaymentState_BackfillsLegacyOrders_AndDownIsSafe`) với SQLite "no such table" khi MigrateAsync chạy song song (mỗi test dùng GUID temp DB riêng); targeted rerun 4/4 pass; rerun ngay lập tức 1120/1120 pass — residual flake khi parallel migration (theo dõi CI, không phải defect logic). **Integrator batch wave 17 (seq 770, HEAD `33939b9`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **1065/1065 passed**, 0 failed, 0 skipped (+62 so với batch 15-16: 6 MSG-010 + 6 PRICING-005 + 8 CATALOG-016 + 8 CATALOG-013 + 10 CART-002 + 12 AUTH-006 + 7 CATALOG-010 + 5 CART-005); **22 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; fresh temp DB migrate1 22/22 EXIT 0, migrate2 no-op; Web DB **11 applied + 11 pending** deploy migrations. **Integrator batch wave 15-16 (seq 723, HEAD `92e854a`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **1003/1003 passed**, 0 failed, 0 skipped (+80 so với batch 12-14: 4 ADMIN-006 + 10 ADMIN-017 + 4 ADMIN-002 + 6 CATALOG-009 + 2 DB-013 + 15 DB-015 + 5 CATALOG-008 + 3 AUTH-007 + 31 DB-020); **22 migrations** coherent incl `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`; `has-pending-model-changes` EXIT 0; fresh temp DB migrate1 22/22 EXIT 0, migrate2 no-op, downgrade tới `20261218092059_AddVariantForeignKeys` EXIT 0, re-up EXIT 0; Web DB **11 applied + 11 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`, `AddOrderRefundState`, `MakeVariantIdsNullable`, `AddVariantForeignKeys`, `AddUserAddressDefaultFilteredUniqueIndex`). **Integrator batch wave 12-14 (seq 656, HEAD `04abf31`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **923/923 passed**, 0 failed, 0 skipped (+151 so với wave 11: 17 PAYMENT-008 + 25 ADMIN-014 + 13 DB-007 + 5 CATALOG-006 + 4 ADMIN-005 + 3 CATALOG-012 + 5 ADMIN-007 + 16 ORDER-009 + 7 MSG-015 + 28 ORDER-005 + 8 CART-012 + 6 ADMIN-016 + 11 ADMIN-018 + 3 MSG-012); **21 migrations** coherent incl DB-007's `20261218092037_MakeVariantIdsNullable` + `20261218092059_AddVariantForeignKeys`; `has-pending-model-changes` EXIT 0; fresh temp DB migrate1 21/21 EXIT 0, migrate2 no-op, downgrade tới `20261218075209_AddOrderRefundState` EXIT 0, re-up EXIT 0; Web DB **11 applied + 10 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`, `AddOrderRefundState`, `MakeVariantIdsNullable`, `AddVariantForeignKeys`). **Integrator wave 11 (seq 553, HEAD `ed42cee`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **772/772 passed**, 0 failed, 0 skipped (+36 so với wave 10: 14 PAYMENT-006 + 13 ADMIN-013 + 3 STOCK-005 + 6 MSG-009); **19 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; Web DB hiện **11 applied + 8 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`, `AddOrderRefundState`). **Integrator wave 10 (seq 521, HEAD `6725c96`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **736/736 passed**, 0 failed, 0 skipped (+63 so với wave 9: 27 PAYMENT-004 + 7 RMA-007 + 9 MSG-008 + 10 MSG-007 + 10 CATALOG-011); **19 migrations** coherent (mới `20261218075209_AddOrderRefundState`: `Orders.RefundedAmount` + `OrderItems.ReturnedQuantity` + backfill); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định (19/19 applied); Web DB hiện **11 applied + 8 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`, `AddOrderRefundState`). **Integrator wave 9 (seq 482, HEAD `e81a3ea`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **673/673 passed**, 0 failed, 0 skipped (+53 so với wave 8: 15 ORDER-003 + 9 AUTH-005 + 3 DB-010 + 5 CATALOG-005 + 7 CART-004 + 14 MSG-006); **18 migrations** coherent (mới `20261218070611_AddOrderIdempotencyKey`: `Orders.IdempotencyKey` nullable max 64 + unique index `(UserId, IdempotencyKey)`, drop `IX_Orders_UserId`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định (18/18 applied); Web DB hiện **11 applied + 7 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`). **Integrator wave 8 (seq 443, HEAD `1964904`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **620/620 passed**, 0 failed, 0 skipped (+54 so với wave 7D: 10 AUTH-004 + 18 ADMIN-010 + 5 DB-017 + 9 CATALOG-004 + 4 CATALOG-007 + 8 MSG-005); **17 migrations** coherent (không đổi; không thêm migration); `has-pending-model-changes` EXIT 0; Web DB hiện **11 applied + 6 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`). **Integrator wave 7D (seq 400, HEAD `e6d3e97`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **566/566 passed**, 0 failed, 0 skipped (+34 so với wave 7C: 9 DB-002 + 11 DB-009 + 4 RMA-006 + 5 MSG-004 + 5 ADMIN-008); **17 migrations** coherent (mới `20261217165028_ReconcileStockSsot`, `20261217165201_AddPointLedgerAndDebt`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định (17/17 applied); Web DB hiện **11 applied + 6 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`). **Integrator wave 7C (seq 364, HEAD `422ea41`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (incremental; full compile chỉ còn 1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **532/532 passed**, 0 failed, 0 skipped (+27 so với wave 7B: 4 ORDER-002 + 5 RMA-005 + 7 RMA-008 + 2 ADMIN-003 + 5 ADMIN-009 + 4 DB-011); **15 migrations** coherent (không thêm migration); `has-pending-model-changes` EXIT 0; Web DB hiện **11 applied + 4 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`). Lần tích hợp đầu **FAIL seq 353** (HEAD `1d3e88f`, `Failed: 1, Passed: 531, Total: 532`): guard DB-011 bắt `EnsureCreated()` trong 3 test harness mới (ORDER-002, ADMIN-003, ADMIN-009); rework test-only `cae32e0`/`9b18139`/`5ac9d2f` đổi sang `Migrate/MigrateAsync`, prover/critic recheck PASS, integrator rerun PASS. **Integrator wave 7B (seq 312, HEAD `a1c3bd6`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **505/505 passed**, 0 failed, 0 skipped (+47 so với wave 7A: 13 PAYMENT-003 + 4 ADMIN-001 + 8 ADMIN-004 + 9 RMA-003 + 6 RMA-004 + 7 ADMIN-015); **15 migrations** coherent (mới `20261217154042_AddPaymentTransactions`: bảng `PaymentTransactions` + unique `ProviderOrderId` index + backfill legacy); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB hiện **11 applied + 4 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`) — deploy note. **Integrator wave 7A (seq 271, HEAD `855e149`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **458/458 passed**, 0 failed, 0 skipped (+20 so với wave 6: 20 PAYMENT-002 tests); **14 migrations** coherent (mới `20261217150433_AddOrderPaymentState`: `Orders` payment state columns + `ProviderTransactionId`/`ProviderOrderId` unique index); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB hiện **11 applied + 3 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`) — deploy note. **Integrator wave 6 (seq 246, HEAD `8fc17be`):** `dotnet build TaiNgheVN.sln` → succeeded, 0 errors (1 pre-existing CS8602 warning tại `Edit.cshtml:147`, non-blocking); `dotnet test TaiNgheVN.sln` → **438/438 passed**, 0 failed, 0 skipped (+18 so với wave 5: 9 RMA-002 + 9 CART-001 characterization); **13 migrations** coherent (mới `20261217135109_AddReturnRequestIdempotencyKey`: nullable `IdempotencyKey` TEXT(64) + unique index `(UserId, IdempotencyKey)`); `has-pending-model-changes` EXIT 0; fresh temp DB migrate 2 lần ổn định; Web DB hiện **11 applied + 2 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`). **Wave 5 (seq 221, HEAD `c2ffb75`):** **420/420 passed** (+29); `has-pending-model-changes` EXIT 0 ("No changes have been made to the model since the last migration." — seed drift đã đóng bởi DB-001); same 12 migrations coherent, fresh DB migrate 2 lần ổn định; Web DB 11 applied + 1 pending `AddReturnRequestPointsRevoked`. **Wave 4 (seq 201, HEAD `0304a7b`):** **391/391 passed** (+22); **Wave 3 (seq 176, HEAD `4f6b570`):** **369/369 passed** (+43); **Wave 2 (seq 153, HEAD `277355a`):** **326/326 passed**; **Wave 1 (seq 117, HEAD `6254b84`):** **263/263 passed**.

### Counts theo unique canonical root (113)

| Severity | Tổng canonical | Fixed | Invalid | Pending |
| :--- | ---: | ---: | ---: | ---: |
| Critical | 0 | 0 | 0 | 0 |
| High | 22 | 21 | 1 | 0 |
| Medium | 54 | 54 | 0 | 0 |
| Low | 37 | 37 | 0 | 0 |
| **Tổng** | **113** | **112** | **1** | **0** |

*Ghi chú đếm:* raw issue files 145 — **143 file** đã chuyển `status: fixed` (112 canonical + 31 alias); **1 file** `status: invalid` ([[ISSUE-CART-001_login-merge-noop-http-user-anonymous]], canonical, false-positive verified wave 6, **không** tính fixed); **0 partial alias audited**; [[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]] chỉ cover một phần nên giữ `audited` (raw file còn lại); **0 canonical pending**. Counts unique canonical giữ theo dedupe ở §5: **High 22/22 resolved** (21 fixed + 1 invalid CART-001), **Medium 54/54 fixed**, **Low 37/37 fixed**, tổng **113/113 resolved** (112 fixed + 1 invalid). Tổng test tích hợp hiện tại: **1510/1510 passed** (batch wave 32 FINAL).

### Wave 1 — 5 canonical roots fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Alias resolved |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-MSG-001_chat-read-broadcast-clears-admin-unread]] | High | `5455913` | `733147e` | prover-chat PASS seq 89 | critic-1 PASS seq 92 | wave 1 PASS seq 117 (targeted 6/6; integrated 263/263) | — |
| [[ISSUE-MSG-002_account-email-send-unhandled-exception]] | High | `dea6b0d` | `74fe124` | prover-email PASS seq 99 | critic-1 PASS seq 102 | wave 1 PASS seq 117 (targeted 6/6; integrated 263/263) | — |
| [[ISSUE-CATALOG-002_fixed-variant-sale-ignored-vs-admin-filter]] | High | `77babc8` | `e80740a` | prover-catalog PASS seq 97 | critic-2 PASS seq 104 | wave 1 PASS seq 117 (targeted 6/6; integrated 263/263) | — |
| [[ISSUE-ADMIN-012_role-update-ignores-result-nonatomic]] | High | `c003196` | `0ce933d` | prover-admin PASS seq 108 | critic-2 PASS seq 112 | wave 1 PASS seq 117 (targeted 11/11; integrated 263/263) | — |
| [[ISSUE-RMA-001_approve-double-refund-no-atomic-guard]] | High | `c0e1378` | `ba716e7` | prover-rma PASS seq 110 | critic-1 PASS seq 113 | wave 1 PASS seq 117 (targeted 7/7; integrated 263/263; migration coherent) | [[ISSUE-DB-004_return-approve-not-idempotent]] |

### Wave 2 — 4 canonical roots fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-AUTH-002_external-login-silent-link-prehijack]] | High | `d28a9f1` | `3aea5ba` | prover-auth PASS seq 126 | critic-1 PASS seq 128 | wave 2 PASS seq 153 (targeted 9/9; integrated 326/326) | Bỏ auto-link/auto-confirm; AUTH-001 riêng vẫn open |
| [[ISSUE-STOCK-002_po-product-level-import-for-variant-product]] | High | `8a6641f` (rework; prior `39a2b46`) | `c9fab89` | prover-stock PASS seq 147 | critic-2 PASS seq 149 (sau reject seq 134) | wave 2 PASS seq 153 (targeted 14/14; integrated 326/326) | Reject → rework đã đóng |
| [[ISSUE-CATALOG-001_sale-price-and-enddate-write-validation]] | High | `2536909` (rework; prior `a3b90b3`) | `a02d456` | prover-catalog PASS seq 144 | critic-2 PASS seq 143 (sau reject seq 138) | wave 2 PASS seq 153 (targeted 32/32; integrated 326/326) | Reject → rework đã đóng |
| [[ISSUE-PAYMENT-001_simulator-noop-callback]] | High | `d554490` | `cc659da` | prover-payment PASS seq 139 | critic-1 PASS seq 141 | wave 2 PASS seq 153 (targeted 8/8; integrated 326/326) | — |

### Wave 3 — 3 canonical roots fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-MSG-003_production-local-email-fallback-token-pii]] | High | `d29f912` | `9b9edca` | prover-email PASS seq 163 | critic-2 PASS seq 166 | wave 3 PASS seq 176 (targeted 8/8; integrated 369/369) | — |
| [[ISSUE-DB-006_po-complete-race-silent-skip]] | High | `c13ca35` | `6860148` | prover-stock PASS seq 167 | critic-1 PASS seq 169 | wave 3 PASS seq 176 (targeted 9/9; integrated 369/369) | Alias [[ISSUE-STOCK-003_po-complete-double-import-race]] fixed; STOCK-013 chỉ partial, giữ audited |
| [[ISSUE-ORDER-001_momo-cancel-pending-order-paid-orphan]] | High | `82f1707` (rework; prior `3a8bf36`) | `7ad920d` + follow-up `e19e4c7` | prover-order PASS seq 172 | critic-1 PASS seq 174 (sau reject seq 170) | wave 3 PASS seq 176 (targeted 28/28; integrated 369/369) | Reject → rework đã đóng |

### Wave 4 — 2 canonical roots fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-AUTH-001_external-login-2fa-bypass]] | High | `51ef4cf` (test-only; root `d28a9f1` wave 2) | — (red evidence ở baseline `6254b84`: 8 failed / 2 passed) | prover-auth2 PASS seq 194 | critic-3 PASS seq 198 | wave 4 PASS seq 201 (targeted 10/10; pre-int full 379/379; integrated 391/391) | Closure bằng root fix wave 2 `d28a9f1`; production unchanged; residual policy Facebook `email_verified` + [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] vẫn open |
| [[ISSUE-STOCK-004_product-edit-bypasses-stocklog-and-race]] | High | `6abc832` | `b155c5a` | prover-stock2 PASS seq 196 | critic-4 PASS seq 199 | wave 4 PASS seq 201 (targeted 12/12; pre-int full 381/381; integrated 391/391) | Alias [[ISSUE-DB-003_concurrency-token-bypassed-by-stock-writes]] fixed; residual Create-stock-Manager + file/AuditLog ngoài tx (pre-existing) |

### Wave 5 — 2 canonical roots fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-AUTH-003_forwarded-headers-rate-limit-bypass]] | High | `fe224cf` (rework; prior `f268529`) | `be95de7` + follow-up `9f4b3f1` | prover-xff PASS seq 213, recheck seq 217 | critic-4 PASS seq 219 (sau reject seq 215) | wave 5 PASS seq 221 (targeted 26/26; pre-int full 417/417; integrated 420/420) | Reject → rework đã đóng (ambient env neutralization + CIDR host-bit//0); alias [[ISSUE-CART-009_rate-limit-ip-spoof-via-trusted-xff]] fixed; residual AuditLogger raw IP + extra rate limits |
| [[ISSUE-DB-001_nondeterministic-seed-migration-churn]] | High | `12e47d8` | `7ffecbc` | prover-db PASS seq 209 | critic-3 PASS seq 211 | wave 5 PASS seq 221 (targeted 3/3; pre-int full 394/394; integrated 420/420) | `has-pending-model-changes` EXIT 0; fresh DB migrate 2 lần ổn định; không thêm migration |

### Wave 6 — 2 canonical roots resolved (1 fixed + 1 invalid false-positive, High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-RMA-002_create-race-over-request]] | High | `cf6d35f` | `38ea097` | prover-rma2 PASS seq 241 | critic-6 PASS seq 244 | wave 6 PASS seq 246 (targeted 9/9; pre-int full 429/429; integrated 438/438) | Serialize create trong transaction `Serializable` (SQLite `BEGIN IMMEDIATE`), reject overflow thay vì clamp, idempotency key + unique index `(UserId, IdempotencyKey)`; migration mới `20261217135109_AddReturnRequestIdempotencyKey`; `has-pending` EXIT 0; alias [[ISSUE-DB-005_return-create-quantity-race]] fixed; Web DB còn 2 pending deploy migrations |
| [[ISSUE-CART-001_login-merge-noop-http-user-anonymous]] | High | — (invalid false-positive; verification-only `6a627d9` test-only) | — (baseline `0b4b3c1`: 9/9 pass) | prover-cart PASS seq 239 | critic-5 PASS seq 243 | wave 6 PASS seq 246 (targeted 9/9; integrated 438/438) | Không sửa production; premise bị bác bỏ trên .NET 8.0.34 vì `SignInManager.SignInWithClaimsAsync` set `Context.User = userPrincipal`; cả 6 login path merge + xoá `ShoppingCart` trên baseline; giữ 9 characterization tests; [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]] vẫn open |

### Wave 7A — 1 canonical root fixed (High)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-002_no-payment-state-status-conflation]] | High | `8d38561` (rework; prior `9c273a5`) | `7b7b8a5` + follow-up `f75cf9a` | prover-pay2 PASS seq 263, recheck seq 267 | critic-7 PASS seq 269 (sau reject seq 265) | wave 7A PASS seq 271 (targeted 20/20; pre-int full 458/458; integrated 458/458) | Reject → rework đã đóng (legacy MoMo settlement dead-end + Pending BankTransfer bypass); thêm `PaymentStatus` SSOT + `PaidAtUtc/PaidAmount/ProviderTransactionId/ProviderOrderId` unique index, `ConfirmLegacyOnlinePayment`, migration mới `20261217150433_AddOrderPaymentState`, `has-pending` EXIT 0; residual: concurrent IPN duplicate OrderLog (PAYMENT-005), reports vẫn status-based, paid-then-cancelled stays Paid (RMA-007), migration unique index rủi ro dirty legacy data |

### Wave 7B — 6 canonical roots fixed (1 High + 5 Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-003_momo-multiple-transactions-double-pay]] | High | `61d66bd` | `5a82f42` | prover-pay3 PASS seq 308 | critic-7 PASS seq 310 | wave 7B PASS seq 312 (targeted 13/13; pre-int full 471/471; integrated 505/505) | Thêm `PaymentTransaction` + migration `20261217154042_AddPaymentTransactions`; reuse/supersede/duplicate persistence; residual: concurrent IPN/Return (ORDER-002/PAYMENT-005) vẫn open, bỏ throttle poll, query chỉ tx active mới nhất; Web DB +1 pending |
| [[ISSUE-ADMIN-001_dashboard-order-count-status-mismatch]] | Medium | `cc984b1` | `48d9681` | prover-med-b PASS seq 291 | critic-7 PASS seq 296 | wave 7B PASS seq 312 (targeted 4/4, combined 9/9; pre-int full 462/462; integrated 505/505) | Shared `IsRevenueStatus` cohort cho KPI/chart; `DashboardRevenueTests` chỉ set fixture Delivered, assertions giữ nguyên; nhãn view rõ cohort |
| [[ISSUE-ADMIN-004_report-range-only-to-swap-bug]] | Medium | `c046ba2` | `5e982cb` | prover-med-a PASS seq 289 | critic-8 PASS seq 301 | wave 7B PASS seq 312 (targeted 8/8; pre-int full 466/466; integrated 505/505) | Sửa `NormalizeRange` dùng chung Index/Excel/PDF; red rerun độc lập 4 failed/4 passed; view fallback khớp controller |
| [[ISSUE-RMA-003_ui-return-button-orderdate-drift]] | Medium | `30f46aa` | `a93ddcd` | prover-med-c PASS seq 299 | critic-8 PASS seq 304 | wave 7B PASS seq 312 (targeted 9/9; pre-int full 467/467; integrated 505/505) | `ReturnEligibility`/`ReturnEligibilityService` SSOT cho UI + GET/POST Create; red rerun độc lập 5 failed; residual remaining-qty (RMA-008) |
| [[ISSUE-RMA-004_admin-refund-preview-gross-drift]] | Medium | `eeb25c5` | `405d783` | prover-med-a PASS seq 305 | critic-8 PASS seq 307 | wave 7B PASS seq 312 (targeted 6/6; pre-int full 464/464; integrated 505/505) | `ReturnRefundCalculator` SSOT cho preview + Approve (loại ship, phân bổ giảm giá, cap lũy kế); red rerun độc lập 6/6 fail; DemoDataSeeder (RMA-011) vẫn open |
| [[ISSUE-ADMIN-015_banners-never-rendered-stale-cache]] | Medium | `2115e03` | `c0e605e` | prover-med-a PASS seq 297 | critic-7 PASS seq 302 | wave 7B PASS seq 312 (targeted 7/7; pre-int full 465/465; integrated 505/505) | Render `Model.Banners` + `HomeCache.Invalidate` sau 4 mutation admin + `SafeBannerLink`; residual read-set race/cache 5 phút; ADMIN-016/017 vẫn open |

### Wave 7C — 6 canonical roots fixed (1 High + 5 Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-ORDER-002_momo-confirm-nonatomic-overwrite-cancelled]] | High | `66ccb10` + rework `cae32e0` | `59abf8e` | prover-order2 PASS seq 344, recheck seq 359 | critic-7 PASS seq 350 + critic-8 recheck seq 360 | wave 7C PASS seq 364 (targeted 4/4; pre-int full 509/509; integrated 532/532) | CAS `ExecuteUpdate` + transaction Serializable + fresh reload; integrator-fail seq 353 (DB-011 guard EnsureCreated) → rework harness-only `cae32e0`; aliases [[ISSUE-DB-019_momo-confirm-non-atomic]], [[ISSUE-PAYMENT-005_momo-confirm-race-and-duplicate-log]] fixed; residual Refunded/late callback, SqliteException 500 |
| [[ISSUE-RMA-005_manager-complete-role-mismatch]] | Medium | `7a6cf91` | `9ff4072` | prover-med-a PASS seq 333 | critic-8 PASS seq 339 | wave 7C PASS seq 364 (targeted 5/5; pre-int full 510/510; integrated 532/532) | `ReturnRolePolicy` SSOT (Staff=Admin,Manager; Complete=Admin) + `CanComplete` server-side + view gate; red rerun độc lập 2 failed/3 passed; residual HTTP pipeline/razor render |
| [[ISSUE-RMA-008_form-prior-qty-silent-clamp]] | Medium | `62c38d7` | `537711c` | prover-med-c PASS seq 334 | critic-7 PASS seq 341 | wave 7C PASS seq 364 (targeted 7/7; pre-int full 512/512; integrated 532/532) | `SumPriorQuantities` SSOT GET/POST; form hiển thị prior/remaining, disable hết hàng; POST reject kèm tên SP + remaining; giữ RMA-002 |
| [[ISSUE-ADMIN-003_dashboard-unbounded-orders-load]] | Medium | `9154f4c` + rework `9b18139` | `5a4f3ee` | prover-med-b PASS seq 331, recheck seq 361 | critic-7 PASS seq 337 + critic-8 recheck seq 365 | wave 7C PASS seq 364 (targeted 2/2, related 11/11; pre-int full 507/507; integrated 532/532) | SQL aggregate/bounded reads + projection; integrator-fail seq 353 → rework harness-only `9b18139` (EnsureCreated→Migrate); residual tie-break best sellers, server-local TZ |
| [[ISSUE-ADMIN-009_pdf-export-silent-truncation]] | Medium | `e586e47` + rework `5ac9d2f` | `9d7d7e4` | prover-med-b PASS seq 348, recheck seq 361 | critic-7 PASS seq 351 + critic-8 recheck seq 365 | wave 7C PASS seq 364 (targeted 5/5; pre-int full 510/510; integrated 532/532) | Bỏ cap 40/30/40 trong `ToPdf`, full rows + low-stock subtotal note; integrator-fail seq 353 → rework harness-only `5ac9d2f` (MigrateAsync); residual PDF test helper/visual |
| [[ISSUE-DB-011_tests-ensurecreated-mask-drift]] | Medium | `84899cf` | `7cc305d` | prover-dbtests PASS seq 338 | critic-8 PASS seq 342 | wave 7C PASS seq 364 (targeted 4/4; pre-int full 509/509; integrated 532/532) | Test-only (19 harness `EnsureCreated`→`Migrate/MigrateAsync` + guard/parity test); branch tên `fix-db-testmigrate`; residual suite chậm hơn ~26s→~40s, guard top-level only |

### Wave 7D — 5 canonical roots fixed (1 High + 4 Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-DB-002_stock-dual-source-of-truth-drift]] | High | `a7717b1` (rework; prior `46578d1`) | `2ba27e3` + follow-up `e8d61be` | prover-dbssot PASS recheck seq 396 (sau reject seq 394) | critic-8 PASS seq 398 | wave 7D PASS seq 400 (targeted 9/9; related 64/64; pre-int full 541/541; integrated 566/566) | Reject → rework đã đóng (non-variant `COALESCE(SUM,0)` fallback chết + deleted-variant invariant); `EffectiveStock` CASE/EXISTS + `SyncStockFromVariants` + migration `20261217165028_ReconcileStockSsot`; aliases [[ISSUE-STOCK-001_product-stock-vs-variant-stock-invariant-drift]], [[ISSUE-CATALOG-003_product-stock-vs-variant-stock-invariant]] fixed; residual stored aggregate không DB constraint, deleted-variant restock log 0 |
| [[ISSUE-DB-009_orderrepository-getallasync-hiding]] | Medium | `1fc2771` | `e399ed6` | prover-med-c PASS seq 383 | critic-8 PASS seq 390 | wave 7D PASS seq 400 (targeted 11/11; pre-int full 543/543; integrated 566/566) | Virtual base + override + AsNoTracking + Include/tie-break sort; staff redirect Admin Details, legacy view `DiscountedTotal`, xoá dead view; alias [[ISSUE-ORDER-006_legacy-orders-controller-broken-hidden-repo-method]] fixed; residual unpaginated legacy Index, route redirect chưa HTTP E2E |
| [[ISSUE-RMA-006_points-clawback-silent-cap]] | Medium | `f0aa85d` | `ad26948` | prover-med-c PASS seq 391 | critic-7 PASS seq 393 | wave 7D PASS seq 400 (targeted 4/4; pre-int full 536/536; integrated 566/566) | `PointsDebt` + `PointTransaction` ledger unique Reference + `MembershipPointsService` (clawback collect min, shortfall→debt; Delivered settle debt trước) + migration `20261217165201_AddPointLedgerAndDebt`; rounding `AwayFromZero`; UI debt Profile/Success/Admin Return Details; residual seed không Opening ledger, DB-017 out of scope |
| [[ISSUE-MSG-004_customer-chat-unread-not-initialized]] | Medium | `b2c28ec` | `b532f45` | prover-med-a PASS seq 379 | critic-8 PASS seq 386 | wave 7D PASS seq 400 (targeted 5/5; pre-int full 537/537; integrated 566/566) | History trả `{unreadCount, messages[]}` (COUNT toàn room ngoài 200-window) + chat.js khởi tạo badge/historyUnread/pendingRead; giữ MSG-001 + XSS textContent; residual JS test static, không HTTP MarkRead khi SignalR offline |
| [[ISSUE-ADMIN-008_conversion-rate-wrong-cohorts]] | Medium | `df01be4` | `b354ff3` | prover-med-b PASS seq 381 | critic-7 PASS seq 384 | wave 7D PASS seq 400 (targeted 5/5, related 28/28; pre-int full 537/537; integrated 566/566) | Conversion = active Customer role (loại Admin/Manager/locked) ∩ distinct buyer có order CompletedStatuses; guest/staff vẫn tính revenue; view label/tooltip rõ; residual LockoutEnabled flag, in-memory intersect |

### Wave 8 — 6 canonical roots fixed (Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-AUTH-004_jwt-no-revocation]] | Medium | `43fd6cf` | `5ec077c` | prover-med-c PASS seq 426 | critic-8 PASS seq 439 | wave 8 PASS seq 443 (targeted 10/10; pre-int full 576/576; integrated 620/620) | `sst` claim = SecurityStamp + `OnTokenValidated` fail-closed (user/stamp/lockout) + rotate stamp ở Logout/2FA/recovery; TokenRequest validation 400; residual logout invalidates mọi session/device, legacy JWT thiếu sst invalid |
| [[ISSUE-ADMIN-010_coupon-create-missing-validation]] | Medium | `2fa8567` | `1a8d92f` | prover-med-a PASS seq 418 | critic-8 PASS seq 433 | wave 8 PASS seq 443 (targeted 18/18; pre-int full 584/584; integrated 620/620) | Entity Range annotations + shared `ValidateCoupon` Create/Edit + Toggle expiry guard + Create force `TimesUsed=0`; alias [[ISSUE-PRICING-002_coupon-admin-create-negative-bounds]] fixed; residual DB không CHECK, ADMIN-011 expiry UTC boundary vẫn open |
| [[ISSUE-DB-017_membership-points-lost-update]] | Medium | `7cd24be` | `128e6cf` | prover-med-c PASS seq 435 | critic-7 PASS seq 438 | wave 8 PASS seq 443 (targeted 5/5; RMA regressions 20/20; pre-int full 571/571; integrated 620/620) | Optimistic CAS `ExecuteUpdate WHERE MembershipPoints=before AND PointsDebt=before` + retry 64 + join/own tx; ledger/debt/RMA-006 preserved; residual CAS không bump ConcurrencyStamp, exhaustion DbUpdateConcurrencyException |
| [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]] | Medium | `22abfca` | `f6e90f9` | prover-med-b PASS seq 432 | critic-8 PASS seq 441 | wave 8 PASS seq 443 (targeted 9/9; pre-int full 575/575; integrated 620/620) | Cache key `semantic-suggest:`+CanonicalKey, cache top 12 + slice per request, clamp shared `MaxLimit=12`, ProductsApi thêm `originalPriceFormatted`; residual CATALOG-016 stale 10 phút vẫn open |
| [[ISSUE-CATALOG-007_sale-badge-stale-on-variant-switch]] | Medium | `58065ba` | `f43c837` | prover-med-b PASS seq 422 | critic-7 PASS seq 429 | wave 8 PASS seq 443 (targeted 4/4; pre-int full 570/570; integrated 620/620) | Helper variant sale SSOT trên `Product`, API trả `originalPrice/isOnSale/discountPercentage`, Details JS cập nhật badge/original price qua `textContent`; residual DOM chưa browser E2E |
| [[ISSUE-MSG-005_chat-send-silent-failure-and-drop]] | Medium | `901a855` | `c0652d3` | prover-med-a PASS seq 430 | critic-7 PASS seq 437 | wave 8 PASS seq 443 (targeted 8/8; pre-int full 574/574; integrated 620/620) | `SendMessage` trả persisted payload + `HubException` rỗng/>2000; customer optimistic pending + rollback/restore + toast; admin chỉ clear input sau confirmed `res.id`; giữ MSG-001/004 + XSS; residual JS static test, broadcast-after-persist edge |

### Wave 9 — 6 canonical roots fixed (Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-ORDER-003_placeorder-idempotency-unreachable-after-success]] | Medium | `df01cea` | `87d254b` | prover-order2 PASS seq 473 | critic-8 PASS seq 475 | wave 9 PASS seq 482 (targeted 15/15; pre-int full 635/635; integrated 673/673) | DB idempotency `Order.IdempotencyKey` + unique `(UserId, IdempotencyKey)` + migration `20261218070611_AddOrderIdempotencyKey`; check DB trước empty-cart guard, remove Session/static cache, server-issued token; residual replay skip side effects, key optional, SQLite NULL distinct |
| [[ISSUE-AUTH-005_2fa-enrollment-recovery-no-reauth]] | Medium | `a1bf81f` | `b79a2a1` | prover-med-a PASS seq 469 | critic-7 PASS seq 471 | wave 9 PASS seq 482 (targeted 9/9, AUTH-004 10/10; pre-int full 629/629; integrated 673/673) | Step-up password + session marker 5 phút cho GET secret/Enable/ResetRecoveryCodes; giữ AUTH-004 stamp rotation; residual OAuth-only không có password, thiếu `[EnableRateLimiting("auth")]` |
| [[ISSUE-DB-010_relative-connection-duplicate-db-drift]] | Medium | `99ca876` | `6552399` | prover-dbconn PASS seq 478 | critic-7 PASS seq 480 | wave 9 PASS seq 482 (targeted 3/3; pre-int full 623/623; integrated 673/673) | `DatabaseConnectionResolver` + pin ContentRootPath theo assembly, fail-fast DataSource, log path, bỏ hardcoded `E:` trong e2e script; residual root stale DB/e2e-backup trên disk main, ancestor csproj heuristic |
| [[ISSUE-CATALOG-005_semantic-suggest-token-weight-collapsed]] | Medium | `8beb47c` | `e3969c8` | prover-med-b PASS seq 460 | critic-7 PASS seq 465 | wave 9 PASS seq 482 (targeted 5/5, CATALOG-004/DB-002 23/23; pre-int full 625/625; integrated 673/673) | Field-weighted TF `Name*3/Brand*2/Desc*1/Specs*1` qua `TokenCounts` + DF distinct; giữ cache CATALOG-004/synonyms/price/stock; residual TF không saturation, Take(500) order, CATALOG-016 stale cache |
| [[ISSUE-CART-004_remove-conflicting-variant-contradicts-multivariant-schema]] | Medium | `ab2e10c` | `e949873` | prover-med-c PASS seq 463 | critic-8 PASS seq 468 | wave 9 PASS seq 482 (targeted 7/7, cart regressions 27/27; pre-int full 627/627; integrated 673/673) | Xóa `RemoveConflictingVariant` khỏi `AddJson/Add/BuyNow`, giỏ pair-keyed `(ProductId, VariantId)` khớp unique index 3 cột; alias [[ISSUE-DB-014_cart-variant-conflict-drift]] fixed; residual ChangeVariant 2 SaveChanges, chưa concurrency test |
| [[ISSUE-MSG-006_newsletter-endpoint-orphan-ui-tempdata]] | Medium | `0b4a675` | `19dd91f` | prover-med-a PASS seq 459 | critic-8 PASS seq 467 | wave 9 PASS seq 482 (targeted 14/14; pre-int full 634/634; integrated 673/673) | Form `#newsletter` + `TempData` chuẩn `Success/Error` + `_Layout` role/aria + dedupe case-insensitive + CSS/demo context; residual MSG-010 length 254 vs 200 vẫn open, không rate-limit riêng |

### Wave 10 — 5 canonical roots fixed (Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-004_createpayment-missing-status-guard]] | Medium | `dd26c38` | `ad42ea9` | prover-med-c PASS seq 509 | critic-7 PASS seq 512 | wave 10 PASS seq 521 (targeted 27/27; regression 143/143; pre-int full 700/700; integrated 736/736) | `PaymentSessionPolicy` SSOT + Paid-tx cross-check cho `CreatePayment`/`PayWithMoMo`/`EnsureMoMoPaymentAsync`/`BankGateway`; 409/400 JSON + `[EnableRateLimiting("checkout")]`; residual mixed 200/409 status, simulator pre-check ngoài tx |
| [[ISSUE-RMA-007_return-not-synced-order-reports]] | Medium | `87ca121` (rework; prior `b64fd13`) | `879baa8` | prover-rma7 PASS recheck seq 517 (sau reject seq 515) | critic-7 PASS seq 519 | wave 10 PASS seq 521 (targeted 7/7; related 226/226; pre-int full 680/680; integrated 736/736) | Reject → rework đã đóng (view `OrderDetails` else misbinding); `Order.RefundedAmount` + `OrderItem.ReturnedQuantity` + migration `20261218075209_AddOrderRefundState` + `NetRevenue` Dashboard/Reports/Profile/API + `ReturnEligibility`; residual rounding remainder đa dòng, Complete audit-after-commit |
| [[ISSUE-MSG-008_admin-chat-markread-signalr-only]] | Medium | `2aeaaaa` | `f248dc9` | prover-med-a PASS seq 507 | critic-8 PASS seq 511 | wave 10 PASS seq 521 (targeted 9/9; MSG regressions 54/54; pre-int full 682/682; integrated 736/736) | `ChatMessaging` SSOT + HTTP fallback Admin `MarkRead`/`Send` (CSRF/staff gate) + `ChatHub.MarkRead` trả payload/broadcast khi updated>0; giữ MSG-001/004/005; residual JS static test, addMsg dedupe edge |
| [[ISSUE-MSG-007_adminhub-no-polling-fallback]] | Medium | `5b6a178` | `6020454` | prover-med-a PASS seq 500 | critic-7 PASS seq 503 | wave 10 PASS seq 521 (targeted 10/10; pre-int full 683/683; integrated 736/736) | Polling 12s/visibility/retry 5s độc lập SignalR + coalescing + `r.ok` + `orderId` numeric coercion; server `AdminHub` giữ nguyên; residual JS static test, badge cap 15 |
| [[ISSUE-CATALOG-011_file-storage-side-effects-before-db-commit]] | Medium | `b475643` | `6cd92fd` | prover-med-b PASS seq 498 | critic-8 PASS seq 504 | wave 10 PASS seq 521 (targeted 10/10; related 64/64; pre-int full 683/683; integrated 736/736) | Create/Edit transaction + defer/compensate file delete sau commit, DeleteConfirmed/DeleteGalleryImage DB trước file sau + best-effort log; BannersController (ADMIN-017) ngoài scope; residual file IO trong tx, orphan log-only |

### Wave 11 — 4 canonical roots fixed (Medium)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-006_success-polling-cancelled-marked-paid]] | Medium | `14a499e` | `4c96fc1` | prover-med-c PASS seq 536 | critic-7 PASS seq 541 | wave 11 PASS seq 553 (targeted 14/14; regression 159/159; pre-int full 750/750; integrated 772/772) | `PaymentStatus` thêm `isPaid`; Success view/JS branch Cancelled→Refunded→Paid→unpaid, `stopPolling`, bỏ QR/retry khi hủy/hoàn; alias [[ISSUE-ORDER-004_success-polling-and-callback-fake-paid]] fixed (part 1 + PAYMENT-001 part 2); residual poll 3s vô hạn, JS static test |
| [[ISSUE-ADMIN-013_audit-log-nonatomic-outside-tx]] | Medium | `28875b2` (rework; prior `fb62b1a`) | `0e2045a` + follow-up `054df9f` | prover-med-a PASS recheck seq 548 (sau reject seq 544) | critic-8 PASS seq 551 | wave 11 PASS seq 553 (targeted 13/13; pre-int full 749/749; integrated 772/772) | Reject → rework đã đóng (CreatePO EntityId `'0'`); `AuditLogger` staging-only `AddLog` trước SaveChanges/commit trong transaction mọi call site (Inventory/Orders/Returns/Products Edit); aliases [[ISSUE-ORDER-010_admin-status-audit-outside-transaction]], [[ISSUE-RMA-010_approve-audit-outside-tx]] fixed; residual staging-only footgun, non-relational fallback |
| [[ISSUE-STOCK-005_low-stock-threshold-scope-drift]] | Medium | `4df3801` | `6721b55` | prover-med-b PASS seq 534 | critic-8 PASS seq 540 | wave 11 PASS seq 553 (targeted 3/3; pre-int full 739/739; integrated 772/772) | SSOT `LowStockThreshold=5` strict `<5`, variant-aware alert/filter + Admin low/out tách biệt, Reports/Dashboard/Inventory/7 views dùng chung threshold; residual storefront card vẫn aggregate, Reports dòng vs SP, ngưỡng storefront `<10`→`<5` |
| [[ISSUE-MSG-009_chat-history-caps-unpaginated]] | Medium | `58fe72b` | `bf9b579` | prover-med-b PASS seq 542 | critic-8 PASS seq 546 | wave 11 PASS seq 553 (targeted 6/6; MSG regression 70/70; pre-int full 742/742; integrated 772/772) | Cursor pagination `beforeId`/`afterId` + metadata `hasMore/oldestId/newestId` cho customer/admin; Admin room list paged 50 + search; load-more UI cả 2 phía + XSS giữ nguyên; residual polling fallback no afterId, search không dấu non-ASCII |

### Batch wave 12-14 — 11 canonical roots fixed (1 Medium + 10 Low) + 3 alias fixed + 3 partial alias

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-008_unconfigured-methods-still-offered]] | Medium | `7d39785` | `54a766a` | prover-med-b PASS seq 576 | critic-7 PASS seq 579 | batch seq 656 (targeted 17/17; payment regr 123/123; branch full 789/789; integrated 923/923) | `MoMoOptions.IsConfigured` + `PaymentMethodAvailability` SSOT; ẩn/disable radio không khả dụng + server fail-closed trước side effect (form + JSON); BankTransfer Dev simulator giữ |
| [[ISSUE-ADMIN-014_audit-coverage-gaps]] | Medium | `5af9f1b` | `2911aea` | prover-med-c PASS seq 591 | critic-8 PASS seq 596 | batch seq 656 (targeted 25/25; ADMIN regr 98/98; branch full 797/797; integrated 923/923) | Audit atomic 25 mutation paths ở 6 admin controller (2-step tx cho Create cần Id); aliases [[ISSUE-MSG-013_subscribers-admin-mutations-not-audited]], [[ISSUE-STOCK-012_review-moderation-no-auditlog]] fixed |
| [[ISSUE-DB-007_variantid-no-fk-orphan-refs]] | Medium | `198ccc7` (rework 2; chain `a8d578c`→`f4d2bb4`→`198ccc7`) | `5944153` + `930910f` + `086c808` | prover-med-a PASS recheck seq 629 (sau reject seq 597) | critic-7 PASS seq 635 (sau reject seq 620) | batch seq 656 (targeted 13/13; related 52/52; branch full 785/785; integrated 923/923; 21 migrations) | Nullable VariantId + cleanup + FK Restrict + Edit guard + null propagation; reject→rework ×2 (Reorder/email null + API variantId `0` sentinel); alias [[ISSUE-STOCK-006_deleted-variant-restock-loses-invariant]] fixed (kết hợp DB-002) |
| [[ISSUE-CATALOG-006_semantic-suggest-take500-unordered]] | Low | `2b26ac0` | `e1efbe3` | prover-med-c PASS seq 571 | critic-7 PASS seq 575 | batch seq 656 (targeted 5/5; catalog regr 73/73; branch full 777/777; integrated 923/923) | Bỏ `Take(500)` unordered; projection ordered Id + variants ordered, ranking `ThenBy(Id)`, no tracking; residual load toàn catalog mỗi cache fill, CATALOG-016 stale |
| [[ISSUE-ADMIN-005_debt-row-date-utc-not-localized]] | Low | `92f3978` | `84ee2c8` | prover-med-a PASS seq 573 | critic-8 PASS seq 578 | batch seq 656 (targeted 4/4; related 55/55; branch full 776/776; integrated 923/923) | `DebtRow.Date = UtcToStoreLocal()` một điểm convert; view thêm cột Ngày; filter/sort/DaysOverdue giữ UTC |
| [[ISSUE-CATALOG-012_related-wishlist-card-missing-includes]] | Low | `c1e5cc9` | `715d707` | prover-med-b PASS seq 589 | critic-7 PASS seq 593 | batch seq 656 (targeted 3/3; branch full 775/775; integrated 923/923) | Include Category + approved Reviews + Variants cho related/wishlist; SearchAsync chỉ approved Reviews |
| [[ISSUE-ADMIN-007_analytics-date-boundary-server-tz]] | Low | `66a914c` | `a353b79` | prover-med-b PASS seq 599 | critic-8 PASS seq 605 | batch seq 656 (targeted 5/5; branch full 803/803; integrated 923/923) | Fixed store TZ VN UTC+7 (`ResolveStoreTimeZone`/`StoreDateStartUtc`), boundaries Dashboard/Reports, Dockerfile `TZ=Asia/Ho_Chi_Minh`; expectations VN explicit |
| [[ISSUE-ORDER-009_print-invoice-tax-hardcoded-misleading]] | Low | `17bee27` | `6283407` | prover-med-b PASS seq 607 | critic-8 PASS seq 610 | batch seq 656 (targeted 16/16; branch full 814/814; integrated 923/923) | `StoreOptions.VatRatePercent` + `OrderMath.IncludedVatAmount/VatBreakdown` (goods-only base, loại ship) + PrintInvoice bỏ hardcode 10% |
| [[ISSUE-MSG-015_subscribers-admin-list-truncated-500]] | Low | `b808c95` | `ad5c26a` | prover-med-b PASS seq 633 | critic-8 PASS seq 638 | batch seq 656 (targeted 7/7; related 50/50; branch full 857/857; integrated 923/923) | Phân trang 25 + search server-side dùng chung Index/ExportCsv; totals global vs matching tách rõ; bỏ Take(500) |
| [[ISSUE-ORDER-005_state-machine-duplicated-in-views]] | Low | `51034da` | `3079d9b` | prover-rma7 PASS seq 636 | critic-7 PASS seq 641 | batch seq 656 (targeted 28/28; related 304/304; branch full 878/878; integrated 923/923) | `OrderStateMachine` SSOT (structural + payment-aware `NextStatuses`) thay map/guard lặp ở 14 file controller/view |
| [[ISSUE-CART-012_fe-phone-pattern-blocks-formatted-phone-accepted-by-be]] | Low | `48bb787` | `8efee47` | prover-med-c PASS seq 644 | critic-7 PASS seq 646 | batch seq 656 (targeted 8/8; related 45/45; branch full 858/858; integrated 923/923) | Bỏ `pattern` native trên ShippingPhone; `VnPhone.ValidationMessage` SSOT cho attribute/JSON/JS; adapter vnphone strip non-digit |

**Partial alias (KHÔNG tính canonical fixed — canonical cluster DB-012/DB-020/DB-013 vẫn open):**

| Alias | Cluster | Fix commit | Red | Prover | Critic | Kết quả | Phần còn open |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] | DB-012 | `d1be4e3` | `61e19d7` | prover-med-a PASS seq 639 | critic-8 PASS seq 643 | targeted 6/6; related 115/115; full 856/856 | Phần khác DB-012 open; status audited (partial) |
| [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] | DB-020 | `a5a0032` | `457390e` | prover-med-b PASS seq 626 | critic-8 PASS seq 632 | targeted 11/11; full 861/861 | Phần khác DB-020 open; status audited (partial) |
| [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] | DB-013 | `eb6f083` | `d6b1158` | prover-med-c PASS seq 602 | critic-7 PASS seq 606 | targeted 3/3; full 801/801 | Phần khác DB-013 open; status audited (partial) |

### Batch wave 15-16 — 9 canonical roots fixed (5 Medium + 4 Low) + 5 alias fixed/upgraded

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-ADMIN-006_debt-report-includes-prepaid-pending]] | Medium | `3690171` | `47d4794` | prover-med-b PASS seq 668 | critic-8 PASS seq 674 | batch seq 723 (targeted 4/4; related 220/220; branch full 927/927; integrated 1003/1003) | Receivable = fulfillment status + `IsOutstanding` PaymentStatus; `DaysOverdue` từ OrderLog fulfillment + grace 7 ngày (fallback OrderDate); notes Reports/Excel/PDF đồng bộ |
| [[ISSUE-ADMIN-017_banner-file-deleted-before-commit]] | Low | `28144c3` | `95f5aa5` | prover-med-a PASS seq 670 | critic-7 PASS seq 679 | batch seq 723 (targeted 10/10; related 111/111; full 933/933; integrated 1003/1003) | Create/Edit DB-before-file/compensation + optional ILogger; Delete row+audit trước file best-effort; red test filename adjustment justified |
| [[ISSUE-ADMIN-002_best-seller-gross-revenue-vs-net]] | Low | `9bd0543` | `44296f7` | prover-rma7 PASS seq 676 | critic-8 PASS seq 682 | batch seq 723 (targeted 4/4; related 172/172; full 927/927; integrated 1003/1003) | `OrderMath.AllocatedGoodsRevenue` phân bổ `GoodsPaidTotal` ex-shipping theo remaining qty; nhãn/tooltip "Doanh thu hàng hóa — sau giảm giá, chưa ship, trừ đổi trả" |
| [[ISSUE-CATALOG-009_sort-sale-case-sensitivity-count-drift]] | Medium | `845cb08` (rework; prior `72b2527`) | `d96d4f3` + rework `de44e95` | prover-med-c PASS seq 665, recheck seq 685 | critic-7 PASS seq 671, recheck seq 689 | batch seq 723 (targeted 6/6; related 106/106; full 929/929; integrated 1003/1003) | `ProductSort` SSOT whitelist normalize/IsSale dùng ở repository/API/controller/view/navbar; rework đóng residual `_Layout.cshtml` raw sort compare |
| [[ISSUE-DB-013_demo-seed-stock-log-inconsistency]] | Medium | `f67c9ba` (rework; prior `92c2b62`) | `523f4e5` + rework `6575b93` | prover-med-a PASS recheck seq 698 (sau reject seq 687) | critic-7 PASS seq 704 | batch seq 723 (targeted 2/2; related 153/153; full 925/925; integrated 1003/1003) | Reject → rework đã đóng (khôi phục assertion timeline + thêm `OrderLog` return như Approve); seeder orders StockService/Sale logs/snapshots/tx; returns proportional refund/points/restock/StockLogs/OrderLog; aliases [[ISSUE-RMA-011_demo-seeder-refund-invariant-drift]], [[ISSUE-PRICING-004_demo-seed-order-pricing-drift]], [[ISSUE-MSG-012_demo-chat-seed-not-idempotent]] fixed |
| [[ISSUE-DB-015_address-default-invariant-gap]] | Medium | `4fb1a68` (rework; prior `966a918`) | `fe4cda3` + rework `a2d4cd2` | prover-med-c PASS recheck seq 700 (sau critic reject seq 683) | critic-8 PASS recheck seq 706 | batch seq 723 (targeted 15/15; Address/Checkout/DB 87/87; full 938/938; integrated 1003/1003) | Filtered unique index `UserId WHERE IsDefault=1` + cleanup migration `20261218103223_AddUserAddressDefaultFilteredUniqueIndex`; rework thêm span `asp-validation-for=IsDefault` + trả `IsDefault=true` + test Checkout SaveAddress; alias [[ISSUE-CART-008_address-default-invariant-incomplete]] fixed |
| [[ISSUE-CATALOG-008_live-search-min-length-drift]] | Low | `250be37` | `abc9e48` | prover-med-b PASS seq 702 | critic-7 PASS seq 711 | batch seq 723 (targeted 5/5; related 43/43; full 952/952; integrated 1003/1003) | BE `MinQueryLength=2` SSOT (`SuggestAsync`/`SearchSuggest`) + FE `site.js` trạng thái min-length/chips/no fetch <2/abort |
| [[ISSUE-AUTH-007_jwt-scheme-missing-api-500]] | Low | `4887d44` | `de1a686` | prover-rma7 PASS seq 707 | critic-8 PASS seq 716 | batch seq 723 (targeted 3/3; related 99/99; full 950/950; integrated 1003/1003) | `DisabledJwtBearerAuthenticationHandler` đăng ký scheme `Bearer` fail-closed → 503 JSON cho `/api/orders`, `/api/orders/{id}`, `/api/auth/token` khi thiếu/short key; configured key/ownership giữ nguyên |
| [[ISSUE-DB-020_admin-pagination-unclamped-ordering]] | Low | `bf8a4b3` | `fcd73cb` | prover-med-b PASS seq 709 | critic-7 PASS seq 717 | batch seq 723 (targeted 31/31; full 978/978; integrated 1003/1003) | `AdminPagination` clamp SSOT + tie-breaker timestamp+Id cho 10 controller admin; Reviews pager clamp; ADMIN-018/MSG-015/MSG-009 preserved; alias [[ISSUE-ADMIN-018_auditlogs-pagination-unclamped]] nâng partial → fixed |

**Partial alias còn lại:** [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] (DB-012) giữ `status: audited` vì canonical DB-012 vẫn open (fix `d1be4e3` đã merge; không tính fixed).

### Batch wave 17 — 8 canonical roots fixed (3 Medium + 5 Low) + 1 alias fixed

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-MSG-010_subscriber-email-length-limit-drift]] | Low | `9333385` | `b7c72d7` | prover-med-b PASS seq 728 | critic-8 PASS seq 732 | batch seq 770 (targeted 6/6; branch full 970/970; integrated 1065/1065) | `Subscriber.EmailMaxLength=200` SSOT controller/entity/EF/UI; 200 accepted / 201/254/255 rejected; không cần migration |
| [[ISSUE-PRICING-005_order-confirmation-email-missing-discount-lines]] | Low | `cc4508e` | `4319b67` | prover-med-a PASS seq 730 | critic-7 PASS seq 733 | batch seq 770 (targeted 6/6; related 65/65; branch full 970/970; integrated 1065/1065) | Email thêm dòng giảm giá thành viên/coupon qua `Effective*` + tổng khớp; HTML encode/fallback legacy |
| [[ISSUE-CATALOG-016_suggest-cache-stale-after-admin-edit]] | Low | `04d1e15` | `dfd36bf` | prover-med-b PASS seq 737 | critic-8 PASS seq 743 | batch seq 770 (targeted 8/8; branch full 980/980; integrated 1065/1065) | `CatalogSuggestCache` version+CTS invalidation sau commit khắp Product/Stock mutations; cả 2 cache layer fresh; CATALOG-004/005/006/008 preserved; base `b4399a0`, merge clean |
| [[ISSUE-CATALOG-013_wishlist-toggle-race-unique-violation]] | Low | `694fe9b` | `1a8dc28` | prover-med-c PASS seq 741 | critic-7 PASS seq 745 | batch seq 770 (targeted 8/8; related 97/97; branch full 1023/1023; integrated 1065/1065) | `ToggleWishlistItemAsync` idempotent convergence cho Toggle/ToggleJson/Remove; SQLite unique filter, non-unique error propagate; concurrent test real file/barrier |
| [[ISSUE-CART-002_logout-retains-session-cart-and-coupon]] | Medium | `31df0c1` | `a47bd5c` | prover-med-b PASS seq 750 | critic-8 PASS seq 753 | batch seq 770 (targeted 10/10; branch full 1025/1025; integrated 1065/1065) | `Logout` `Session.Clear()` giữ DB cart; `SessionUserId` marker clear state khác user trên 6 login paths, giữ guest cart/coupon lần đầu; CSRF/security stamp unchanged |
| [[ISSUE-AUTH-006_csp-unsafe-inline]] | Low | `54b2b6b` (rework; prior `13167e6`) | `d051618` + rework `b3e4f26` | prover-med-a PASS recheck seq 756 (sau reject seq 746) | critic-7 PASS seq 761 | batch seq 770 (targeted 12/12; related 282/282; branch full 1015/1015; integrated 1065/1065) | Reject → rework đã đóng (`img-src` chặn VietQR); CSP nonce per request 54 file, bỏ `unsafe-inline`, externalize inline handler/style, self-host Chart/SignalR, `img-src 'self' data: https://img.vietqr.io` exact origin |
| [[ISSUE-CATALOG-010_delete-product-purchaseorder-fk-unhandled]] | Medium | `fc40654` | `88c9ec5` | prover-med-b PASS seq 759 | critic-8 PASS seq 765 | batch seq 770 (targeted 7/7; related 111/111; branch full 1038/1038; integrated 1065/1065) | `HasReferencesAsync` guard toàn bộ FK Restrict (Order/PurchaseOrder ProductId+VariantId) + bắt race FK SQLite → TempData; file delete/cache invalidation/cascade preserved; alias [[ISSUE-DB-008_product-delete-po-guard-missing]] fixed |
| [[ISSUE-CART-005_anonymous-session-cart-stale-price-vs-checkout-reprice]] | Medium | `f6632d1` | `00f28da` | prover-med-c PASS seq 762 | critic-7 PASS seq 766 | batch seq 770 (targeted 5/5; related 166/166; branch full 1036/1036; integrated 1065/1065) | `CartPricing` SSOT live DB repricing cho session cart (identifier+qty) qua Cart/MiniCart/Summary/coupon revalidation/Checkout Reorder; DB-002/CART-001/002/004 preserved |

**Partial alias còn lại:** [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] (DB-012) giữ `status: audited` vì canonical DB-012 vẫn open (fix `d1be4e3` đã merge; không tính fixed).

### Batch wave 18 — 2 canonical roots fixed (1 Medium + 1 Low) + 1 partial alias

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-MSG-011_chatmessage-no-fk-roomid-unbounded]] | Low | `3607178` | `753eef2` | prover-med-b PASS seq 777 | critic-8 PASS seq 782 | batch seq 791 (targeted 10/10; related 20/20; branch full 1063/1063; integrated 1120/1120) | Migration `20261218121817_AddChatMessageUserForeignKeys` FK RoomId/SenderId → AspNetUsers Cascade + SenderId index + cleanup orphan/overlong; ChatMessaging/ChatHub/Admin Send validate room ≤100 & exists; demo seed FK-valid; residual cascade policy xóa history |
| [[ISSUE-CART-006_address-phone-unvalidated-checkout-reinject-bypasses-vnphone]] | Medium | `69ef551` | `fa17c9b` | prover-med-a PASS seq 780 | critic-7 PASS seq 786 | batch seq 791 (targeted 34/34; related 125/125; branch full 1099/1099; integrated 1120/1120) | Core `VnPhone` SSOT + `[VnPhone]` UserAddress + Web adapter/client JS; Addresses trim/validate + Checkout reinjection bypass closed + Program/DemoSeeder valid; fix test split empty-required vs invalid justified |

**Partial alias (KHÔNG tính canonical fixed — DB-012 vẫn open):**

| Alias | Cluster | Fix commit | Red | Prover | Critic | Kết quả | Phần còn open |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]] | DB-012 | `9d40a7b` | `ae87024` | prover-med-c PASS seq 783 | critic-8 PASS seq 787 | targeted 11/11; CATALOG/DB 224/224; branch full 1076/1076 | Sub-minute UTC tick preservation trên minute-precision Edit; canonical DB-012 coupon expiry/CSV/fields khác vẫn open; status audited |

### Batch wave 19 — 6 canonical roots fixed (4 Medium + 2 Low) + 6 alias upgraded

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-DB-012_local-datetime-vs-utc-comparison]] | Medium | `ca063d3` | `a49b556` | prover-med-b PASS seq 801 | critic-8 PASS seq 804 | batch seq 837 (targeted 12/12; related 259/259; branch full 1132/1132; integrated 1223/1223) | Fixed VN store TZ date-only coupon expiry inclusive end-day, coupons/banners/CSV/API Z/SignalR/seeder/review đồng bộ; upgrade aliases [[ISSUE-ADMIN-011_coupon-expiry-utc-date-boundary]], [[ISSUE-PRICING-003_coupon-expiry-date-timezone]], [[ISSUE-CATALOG-014_saleenddate-local-vs-utc]] (prior `9d40a7b`), [[ISSUE-ADMIN-016_banner-schedule-validation-tz]] (prior `d1be4e3`), [[ISSUE-STOCK-010_review-date-timezone-drift]] |
| [[ISSUE-DB-016_length-limits-not-enforced]] | Low* (Medium cluster) | `13832e2` (rework; prior `53959a6`; merge `dbe58f9`) | `a282e17` + rework `a2cb7bd` | prover-med-a PASS recheck seq 831 (sau reject seq 823/824) | critic-7 PASS seq 835 | batch seq 837 (targeted 48/48, combined 69/69; related 338/338; branch full 1216/1216; integrated 1223/1223) | 40-file `TextLimit`+constants+annotations/validations/truncations; reject→rework đã đóng (Address Delete attrs rơi helper + merge STOCK-011 + Address views/tests); aliases [[ISSUE-RMA-009_reason-adminnote-maxlength-drift]] (nâng partial, prior `1ac2c23`), [[ISSUE-STOCK-007_addreview-comment-length-unbounded]] fixed |
| [[ISSUE-STOCK-011_adjust-silent-noop-false-success]] | Low | `67de307` | `55c6de4` | prover-med-a PASS seq 808 | critic-7 PASS seq 810 | batch seq 837 (targeted 15/15; related 128/128; branch full 1144/1144; integrated 1223/1223) | `StockAdjustResult` actual old/new + explicit errors; Inventory Adjust Serializable tx + atomic audit + cache sau commit; callers preserved |
| [[ISSUE-DB-018_coupon-timesused-counter-drift]] | Medium | `12ef67a` | `f49f6e2` | prover-med-b PASS seq 814 | critic-8 PASS seq 819 | batch seq 837 (targeted 6/6; related 334/334; branch full 1147/1147; integrated 1223/1223) | `CouponUsageReconciler` derive TimesUsed từ non-Cancelled orders; seed reconcile/idempotent; cancel paths repair drift trong tx; Admin Reconcile POST+audit; normalized lookup; fix rework reflection shim → direct call + admin audit test (no weakening) |
| [[ISSUE-STOCK-010_review-date-timezone-drift]] | Low | `ca063d3` + test-only `f0819ca` | — | prover-med-c PASS seq 818 | critic-7 PASS seq 821 | batch seq 837 (targeted 6/6; related 302/302; branch full 1147/1147; integrated 1223/1223) | Symptom đã fix bởi DB-012 `ca063d3` (Details review date `ToLocalFromUtc`); test-only verification f0819ca (17:30Z → VN next-day, UTC storage preserved) — không product change |
| [[ISSUE-PAYMENT-009_static-session-momo-state]] | Medium | `e21f812` | `b1eb805` | prover-med-b PASS seq 829 | critic-8 PASS seq 833 | batch seq 837 (targeted 7/7; related 294/294; branch full 1175/1175; integrated 1223/1223) | DB `PaymentTransactions` SSOT từ PAYMENT-003; fix bounds per-order MoMo query throttle bằng DI `IMemoryCache` 2s, retire stale Pending→Failed conditional, Return failure clear session/Failed idempotent, Admin cancel retire Pending tx; DB authoritative restart/cross-node |

**Partial alias còn lại:** 0 (ADMIN-016 & CATALOG-014 đã nâng lên fixed bởi DB-012; STOCK-013 vẫn `audited` partial ngoài cluster).

### Batch wave 20 — 3 canonical roots fixed (2 Medium + 1 Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PRICING-007_cart-summary-omits-membership-discount]] | Medium | `f0b8fe2` | `e23f95f` | prover-med-a PASS seq 844 | critic-8 PASS seq 847 | batch seq 862 (targeted 12/12; related 312/312; branch full 1187/1187; integrated 1274/1274) | `CartPricingSummary` + `CartSummaryService` SSOT cho Cart/MiniCartJson/JSON/Checkout Index/SummaryJson/PlaceOrder; membership tier/cap + coupon stacked; stale coupon revalidate/clear; breakdown views/site.js; residual JSON additive, coupon lookup query |
| [[ISSUE-CATALOG-015_product-invalid-categoryid-fk-500]] | Low | `845e9e4` (rework; prior `f366835`) | `f253432` + rework `09df3d8` | prover-med-b PASS recheck seq 853 (sau reject seq 848) | critic-8 PASS seq 856 | batch seq 862 (targeted 10/10; related 219/219; branch full 1233/1233; integrated 1274/1274) | Reject → rework đã đóng (GET Create null-model NRE do `Model.CategoryId`); `ValidateCategoryExistsAsync` + FK race catch rollback/cleanup/cache + `Model?.CategoryId`; warning line shift Edit.cshtml:148 |
| [[ISSUE-PRICING-009_checkout-nonvariant-price-guard-wrong-field]] | Medium | `877b7c5` | `b8d3929` | prover-med-b PASS seq 857 | critic-7 PASS seq 859 | batch seq 862 (targeted 29/29; related 251/251; branch full 1264/1264; integrated 1274/1274) | `CartController` ResolveLine qua `CartPricing.Resolve` reject effective price ≤0 trước cart mutation; Checkout `CreateOrderAsync` reject empty/subtotal≤0/goodsTotal≤0 (100% coupon) trước tx/stock/coupon/order; residual 100% coupon reject intentional |

### Batch wave 21 — 3 canonical roots fixed (1 Medium + 2 Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-STOCK-008_addreview-duplicate-race-500]] | Low | `aea03c0` | `32e2698` | prover-med-c PASS seq 869 | critic-7 PASS seq 871 | batch seq 896 (targeted 6/6; related 407/407; branch full 1280/1280; integrated 1298/1298) | Catch `DbUpdateException` unique `(UserId, ProductId)` chính xác (SQLite error 19 + message cột) → clear tracker + TempData Error + redirect Details; lỗi FK/unique khác propagate; test interceptor barrier real file SQLite |
| [[ISSUE-STOCK-009_addreview-nonexistent-product-fk-500]] | Low | `46b51e1` | `9fdde6a` | prover-med-c PASS seq 881 | critic-8 PASS seq 884 | batch seq 896 (targeted 8/8, combined STOCK-008 14/14; related 415/415; branch full 1288/1288; integrated 1298/1298) | Guard `Products.AnyAsync` → 404 trước mọi check/write; id rác/orphan OrderItem → NotFound; STOCK-008 fixture adapt FK ghost Orders.UserId assertions giữ nguyên |
| [[ISSUE-PAYMENT-007_unpaid-pending-order-no-expiry]] | Medium | `e2b5503` (rework; prior `110ed0c`) | `78c3ec8` + rework `33307bf` | prover-med-b PASS recheck seq 887 (prover-med-a recheck seq 893) | critic-7 PASS recheck seq 892 (sau reject seq 879) + critic-8 recheck seq 895 | batch seq 896 (targeted 10/10; DB-007 13/13; related 542/542; branch full 1284/1284; integrated 1298/1298) | Reject → rework đã đóng (PendingConfirmation bank-transfer bị auto-cancel); `PaymentExpiresAtUtc` + migration `20261218152724_AddOrderPaymentExpiresAtUtc` + CAS expiry `Unpaid/Pending/Failed` + HostedService + view hints; residual PendingConfirmation chờ Admin reconcile, legacy null không expire |

### Batch wave 22 — 1 canonical root fixed (Medium) + 1 alias fixed

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PRICING-001_shipping-zone-client-controlled-not-persisted]] | Medium | `a85387a` (rework3+seed; chain `6f684bd`→`51b7cf5`→`437f3bc`→`a85387a`) | `f8ff064` + `d9cfed1` + `956c6a7` + `4c98dc3` + `d3e592b` | prover rejects seq 904/908 → prover-med-a PASS seq 912, final seq 918 | critic-7 reject seq 915 → PASS seq 921 | batch seq 925 (targeted 59/59; related 400/400; branch full 1357/1357; integrated 1357/1357) | Prover×2 reject→rework (whole-address substring false-positive; tokenized whitespace/shorthand conflict) + critic reject→rework (form composed-address bypass); `VnLocationsService` + `ShippingFeeCalculator` normalize/catalog validate + `Orders` snapshot (`ShippingProvince/District/Zone/EstimatedDays`) migration `20261218163346_AddOrderShippingZoneSnapshot`; Checkout form/JSON/SummaryJson/LocationsApi + Admin views/API + LegacyAddressMigrator/DemoSeeder; alias [[ISSUE-CART-007_location-inputs-unvalidated-shipping-fee-trust]] fixed |

### Batch wave 23 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PRICING-008_rounding-truncation-vs-refund-awayfromzero]] | Low | `1c8ee56` | `5f1bf52` | prover-med-c PASS seq 933 (prover-med-a seq 936/937) | critic-8 PASS seq 935 | batch seq 942 (targeted 8/8; related 553/553; branch full 1365/1365; integrated 1365/1365) | Unified decimal `AwayFromZero` policy trong `OrderMath` (MembershipDiscountAmount/CouponDiscountAmount/RefundAmount/AllocatedGoodsRevenue/RevokePoints/IncludedVatAmount) + `Product.DiscountPercentage`/`GetVariantDiscountPercentage` decimal AwayFromZero; aggregate refund cap `<= GoodsPaidTotal`; residual +1đ discount/percent behavior change; test class `AuditFix_PRICING008_Tests` naming note |

### Batch wave 24 — 3 canonical roots fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-CART-003_merge-ignores-stock-cap]] | Low | `64c8d79` | `c8f4da9` | prover-med-c PASS seq 949 | critic-8 PASS seq 953 | batch seq 963 (targeted 5/5; related 211/211; branch full 1370/1370; integrated 1387/1387) | `CartPricing.AvailableStock`/`ClampToStock` shared; `DbCartService.MergeSessionCartIntoDb` skip hết hàng + cap merged/existing theo stock, SafeAdd overflow, clear session; Reorder reuse; CART-001/002/005/006 preserved |
| [[ISSUE-ORDER-007_order-date-utc-contract-api-csv]] | Low | `ca063d3` (DB-012) + verification test-only `01ab94c` | — (verification-only, không faked red) | prover-med-a PASS seq 951 | critic-7 PASS seq 956 | batch seq 963 (targeted 8/8 class `AuditFix_ISSUE_ORDER_007`; related 331/331; branch full 1373/1373; integrated 1387/1387) | Symptom đã fix bởi DB-012 `ca063d3` (API `AsUtc` Z, CSV store-local VN, Checkout `nowUtc` TimeProvider); test-only verification; residual `PaymentStatus` raw paidAtUtc out-of-scope |
| [[ISSUE-PAYMENT-014_momo-return-unconditional-success]] | Low | `feab1e7` | `8cff087` | prover-med-a PASS seq 957 | critic-8 PASS seq 960 | batch seq 963 (targeted 9/9; related 173/173; branch full 1374/1374; integrated 1387/1387) | `MoMoReturn` branch outcome (chỉ Confirmed/Replay success; Orphan/Duplicate/Refunded/Error error), clear session, `RecordMoMoFailureAsync` Failed tx non-zero Return/IPN idempotent, IPN 204, Success view failed details/retry; fixture PaidAmount/PaidAtUtc 2-line justified |

### Batch wave 25 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-ORDER-008_missing-initial-orderlog-on-checkout]] | Low | `27cd49a` | `e87ebec` | prover-med-b PASS seq 971 (prover-med-a seq 973) | critic-8 PASS seq 975 | batch seq 978 (targeted 9/9; related 427/427; branch full 1396/1396; integrated 1396/1396) | `CreateOrderAsync` stage initial `OrderLog` Pending (`OldStatus null`, `Timestamp=OrderDate`, `UserId`, `PerformedBy` FullName/Email/'customer' trim+100, Note "Đơn hàng được tạo.") trong cùng transaction/SaveChanges; replay idempotent không log trùng; PAYMENT-002/003/007 assertions chặt hơn; legacy không backfill |

### Batch wave 26 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-MSG-014_signalr-group-names-hardcoded]] | Low | `d00c5c8` | `f621ab7` | prover-med-c PASS seq 986 (prover-med-a seq 990) | critic-7 PASS seq 988 | batch seq 993 (targeted 10/10; related 277/277; branch full 1406/1406; integrated 1406/1406) | `SignalRContract` const SSOT (`Admins`/`Staff`/`room:`/5 event names) + `RoomGroup` helper; refactor AdminHub/ChatHub/ChatMessaging aliases/Admin Chat/Dashboard/Orders/Checkout; wire values byte-identical, client JS pinned bởi test; source scan 0 literal ngoài contract; residual JS literal hardcode, `.cs`-only scan |

### Batch wave 27 — 2 canonical roots fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PRICING-006_points-shown-before-delivery-or-cancelled]] | Low | `c3d750e` | `f8f3fd3` | prover-med-b PASS seq 1002 | critic-8 PASS seq 1006 | batch seq 1013 (targeted 4/4; related 516/516; branch full 1410/1410; integrated 1437/1437) | `OrderPointsPresentation` SSOT (IsCredited/IsProjected/IsCancelled/IsUncreditableDelivered/GetLabel/EarnedReference); API thêm `pointsCredited`; views Account/Admin/PrintInvoice/Success/Confirmation nhãn theo trạng thái; residual status-derived không ledger, full-refund caveat |
| [[ISSUE-CART-010_placeorderjson-unused-duplicate-validation-drift]] | Low | `8451cff` | `1dbdcca` | prover-med-c PASS seq 1004 | critic-7 PASS seq 1008 | batch seq 1013 (targeted 27/27; related 547/547; branch full 1433/1433; integrated 1437/1437) | `CheckoutShippingValidation` pipeline chung cho PlaceOrder + PlaceOrderJson (trim/length DB-016/VnPhone/location/ward/address consistency PRICING-001); DTO DataAnnotations mirror; SaveAddress chỉ persist validated; JSON fail-closed trước side effect; red 22/27 genuine |

### Batch wave 28 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-CART-011_locations-shipping-fee-api-hardcodes-bronze]] | Low | `69557f1` | `e43c110` | prover-med-a PASS seq 1018 | critic-8 PASS seq 1020 | batch seq 1022 (targeted 29/29; related 257/257; branch full 1439/1439; integrated 1466/1466) | `FreeShippingThresholdFor(MembershipLevel)` SSOT (Bronze500k/Silver300k/Gold0) dùng chung `Calculate` + API; optional `membershipLevel` query default Bronze, reject subtotal âm/enum undefined 400, response additive `membershipLevel`; parity test Checkout SummaryJson real DB; residual public quote advisory (checkout recompute), legacy const retained |

### Batch wave 29 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-010_get-polling-side-effects-unbounded]] | Low | `07c5f0b` | `263b18d` | prover-med-b PASS seq 1029 | critic-7 PASS seq 1031 | batch seq 1035 (targeted 10/10; related 462/462; branch full 1447/1447; integrated 1476/1476) | GET Success/PaymentStatus strictly read-only; explicit `POST SyncPaymentStatus` (antiforgery, owner 403, `payment-sync` 20/min) là đường duy nhất query/confirm MoMo, throttle per-order `IMemoryCache` 15s + 8/10 phút; `payment-poll` 60/min; JS inFlight/recursive backoff 3/5/10/30s + auto-stop 5 phút; residual per-node cache, JS transient stop; 10 test adaptations |

### Batch wave 30 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-011_legacy-mock-webhook-route-drift]] | Low | `247e642` | `bda25f0` | prover-med-a PASS seq 1041 | critic-8 PASS seq 1043 | batch seq 1047 (targeted 7/7; related 324/324; branch full 1483/1483; integrated 1483/1483) | Xóa `IPaymentGateway`/`PaymentResult`/`MockPaymentService` + `CreatePayment`/`PaymentWebhook`/`PaymentWebhookDto`/DI/`Payment:WebhookSecret` dev literal; smoke R15 404; PAYMENT-001/003/004 retarget active flow; 25 tests mechanical cleanup; residual docs stale + git history secret placeholder |

### Batch wave 31 — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-012_vietqr-notice-log-state-race]] | Low | `9b64e91` | `18d646b` | prover-med-b PASS seq 1054 | critic-7 PASS seq 1056 | batch seq 1059 (targeted 5/5; related 412/412; branch full 1488/1488; integrated 1488/1488) | `Order.TransferNotifiedAtUtc` durable SSOT + migration `20261218222340_AddOrderTransferNotifiedAtUtc` (backfill log sớm nhất/OrderDate); `ConfirmBankTransferNotice` atomic conditional ExecuteUpdate + 1 log + 1 SignalR payload chung `BankTransfer`; cancel customer chặn đơn đã báo CK; residual non-relational fallback, SignalR best-effort, wire paymentMethod đổi `VietQR`→`BankTransfer` |

### Batch wave 32 FINAL — 1 canonical root fixed (Low)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-PAYMENT-013_requestaborted-cancel-and-http-status]] | Low | `9987a04` | `36338c2` | prover-med-a PASS seq 1065 | critic-8 PASS seq 1067 | batch FINAL seq 1069 (targeted 22/22; related 325/325; branch full 1510/1510; integrated 1510/1510) | MoMo confirmation/payment recording paths dùng `CancellationToken.None` (chỉ read-only GET còn `RequestAborted`); Ensure catch OCE → Failure + mark reservation Failed; post-commit Ensure try/catch giữ đơn Pending/stock; `MoMoPaymentService` check `IsSuccessStatusCode` + log sanitized/redacted + `int? ResultCode` bắt buộc + query `resultCode=0` cần amount/transId; 22 tests real DB; residual OCE leak in-flight, sanitizer caveats |

### Batch wave 33 — follow-up rework ISSUE-CATALOG-004 (reopen → resolved, không đổi canonical count)

| Canonical issue | Sev | Fix commit | Red commit | Prover | Critic | Integrator | Ghi chú |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]] (follow-up) | Medium | `87f2737` + `6c02f63` (rebased main `1f95569`; initial `f6e90f9`/`22abfca` giữ nguyên) | `75fe744` + `bd18c48` | prover-med-b reject seq 1140 → recheck PASS seq 1144 | critic-8 reject seq 1120 → recheck PASS seq 1147 | batch seq 1149 (targeted 17/17; related 92/92; branch full 1518/1518; integrated 1518/1518) | Whitespace cache poisoning (CanonicalKey collapse `\s+` ≠ `Tokens` split space): one `canonicalQuery` cho cache key + Tokens/Expand/ParsePriceRange; `CanonicalTokenArray` dùng chung Tokens (`Distinct`) + TokenCounts (tần suất); giữ CATALOG-005/006/008/016/DB-002; no migration |

**Chi tiết xác minh:** xem section `## Fix Verification` trong từng issue file ở bảng trên (và `## Invalid / False-Positive Verification` cho CART-001; partial alias từng phase có `## Partial Fix Verification` + `## Fixed Upgrade`). **19 reject qua các wave (2 ở wave 2, 1 ở wave 3, 1 ở wave 5, 1 ở wave 7A, 1 ở wave 7D DB-002 seq 394, 1 ở wave 10 RMA-007 seq 515, 1 ở wave 11 ADMIN-013 seq 544, 2 ở batch wave 12-14 DB-007 prover seq 597 + critic seq 620, 1 ở batch 15-16 DB-013 prover seq 687, 1 ở batch 15-16 DB-015 critic seq 683, 1 ở batch wave 17 AUTH-006 prover seq 746, 1 ở batch wave 19 DB-016 prover seq 823/824, 1 ở batch wave 20 CATALOG-015 prover seq 848, 1 ở batch wave 21 PAYMENT-007 critic seq 879, 3 ở batch wave 22 PRICING-001 prover seq 904/908 + critic seq 915) đã được rework và pass lại** (cộng thêm rework cùng-root CATALOG-009 sau critic PASS seq 671 → recheck seq 689); **1 integrator FAIL (wave 7C seq 353, guard DB-011 bắt `EnsureCreated` trong 3 test harness mới) đã được rework test-only và PASS lại seq 364**; **batch 18 có 1 transient flake run #1 (4 test MigrateAsync song song SQLite "no such table") → targeted 4/4 + rerun sạch 1120/1120**; batch 19-32 không flake; cảnh báo build duy nhất (CS8602 `Edit.cshtml:148` sau line shift batch 20; trước đó 147) là pre-existing/non-blocking.

### Final status — remediation complete (batch wave 33 follow-up FINAL)

- **Canonical resolution: 113/113 (không đổi)** — 112 fixed (High 21/22 + Medium 54/54 + Low 37/37) + 1 invalid false-positive ([[ISSUE-CART-001_login-merge-noop-http-user-anonymous]], test-only verification `6a627d9`); **0 canonical open pending**. Raw vault: **143 `status: fixed`** (112 canonical + 31 aliases), 1 invalid, 1 `audited` partial ngoài cluster ([[ISSUE-STOCK-013_createpo-line-validation-and-false-summary]] — chỉ cover một phần); **0 canonical pending**.
- **Live follow-up batch wave 33 (seq 1149, HEAD `adf3f94`):** ISSUE-CATALOG-004 bị critic-8 reject lại (seq 1120 — whitespace cache poisoning `CanonicalKey` vs `Tokens`) → rework rebased trên main `1f95569` (red `75fe744`/`bd18c48`, fix `87f2737`/`6c02f63`) → prover recheck seq 1144 + critic-8 recheck seq 1147 PASS → integrator PASS seq 1149: build 0 errors (1 pre-existing CS8602 warning `Edit.cshtml:148`), **1518/1518 tests passed** (+8 follow-up), 26 migrations coherent unchanged, `has-pending-model-changes` EXIT 0, fresh temp DB migrate 26/26 + no-op + downgrade to `20261218163346_AddOrderShippingZoneSnapshot` + re-up stable. Trạng thái issue giữ `fixed` (rework resolved, không đổi canonical count); chi tiết ở `## Follow-up Fix Verification` trong [[ISSUE-CATALOG-004_semantic-suggest-cache-key-missing-limit]].
- **Integrator trước đó (wave 32 FINAL seq 1069, HEAD `0022f7d`):** 1510/1510 tests, 26 migrations coherent, `has-pending-model-changes` EXIT 0, fresh DB migrate/downgrade/re-up stable.
- **Deployment caveats:** Web DB `TaiNgheVN.Web/TaiNgheVN.db` hiện **11 applied + 15 pending** deploy migrations (`AddReturnRequestPointsRevoked`, `AddReturnRequestIdempotencyKey`, `AddOrderPaymentState`, `AddPaymentTransactions`, `ReconcileStockSsot`, `AddPointLedgerAndDebt`, `AddOrderIdempotencyKey`, `AddOrderRefundState`, `MakeVariantIdsNullable`, `AddVariantForeignKeys`, `AddUserAddressDefaultFilteredUniqueIndex`, `AddChatMessageUserForeignKeys`, `AddOrderPaymentExpiresAtUtc`, `AddOrderShippingZoneSnapshot`, `AddOrderTransferNotifiedAtUtc`) — deploy phải apply 15 migrations này (gồm cleanup dữ liệu: variant ref NULL, stock reconcile, address default, chat orphan, coupon-banner normalize, seed refund/stock). Root DB `TaiNgheVN.db` stale không còn được app chọn (DB-010) nhưng file cũ vẫn trên disk dev. Legacy address/coupon/order rows có caveat xử lý ở từng `## Fix Verification`.
- **Verification caveats (non-blocking, ghi trong từng issue):** nhiều test view/JS là source-contract + Razor build (không Playwright/browser E2E); một số residual được ghi rõ per-issue (vd JS polling/backoff, per-node in-memory cache, non-relational fallback, stale docs PROJECT_CONTEXT/PROJECT_OVERVIEW/test-report, secret placeholder trong git history, wire `paymentMethod` VietQR→BankTransfer ở PAYMENT-012, CATALOG-004 whitespace equivalence/guard cases); test suite tăng dần 263 → 1518; build warning duy nhất là CS8602 `Views/Products/Edit.cshtml:148` pre-existing.
- **Kết luận:** toàn bộ 113 canonical root đã resolved theo 3-gate (prover + critic + integrator); live follow-up CATALOG-004 đã đóng; không còn issue canonical open/pending. Chi tiết từng fix: xem `## Fix Verification` của từng issue file.
test MigrateAsync song song SQLite "no such table") → targeted 4/4 + rerun sạch 1120/1120**; batch 19 không flake; cảnh báo build duy nhất (CS8602 `Edit.cshtml:147`) là pre-existing/non-blocking. **0 High còn open pending** (21/22 fixed + CART-001 invalid false-positive); **4 Medium + 16 Low còn open pending** cho tới khi có wave được duyệt.
