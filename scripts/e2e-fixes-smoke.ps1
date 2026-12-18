param(
    [string]$BaseUrl = "http://localhost:5037"
)

$ErrorActionPreference = "Continue"
$failures = 0

function Check($name, $ok, $detail) {
    if ($ok) { Write-Host "PASS  $name  $detail" -ForegroundColor Green }
    else { Write-Host "FAIL  $name  $detail" -ForegroundColor Red; $script:failures++ }
}

# R11 — friendly 404
$body = (& curl.exe -s "$BaseUrl/this-page-does-not-exist") -join "`n"
$status = [int](& curl.exe -s -o NUL -w "%{http_code}" "$BaseUrl/this-page-does-not-exist")
Check "R11 404 status" ($status -eq 404) "status=$status"
Check "R11 friendly body" ($body -match 'page-title' -and $body -match 'panel') "body length=$($body.Length)"

# R12 — page clamp
$body = & curl.exe -s "$BaseUrl/Products?page=99"
Check "R12 page clamp" ($body -match "product-card" -and $body -notmatch "catalog-empty") "contains product cards"

# R14 — security headers
$headers = & curl.exe -s -D - -o NUL "$BaseUrl/Home"
Check "R14 nosniff" ($headers -match "X-Content-Type-Options:\s*nosniff") "header"
Check "R14 frame options" ($headers -match "X-Frame-Options:\s*DENY") "header"
Check "R14 referrer policy" ($headers -match "Referrer-Policy:\s*strict-origin-when-cross-origin") "header"
Check "R14 CSP" ($headers -match "Content-Security-Policy:") "header"

# R15 — legacy mock webhook route removed (ISSUE-PAYMENT-011)
$webhook = & curl.exe -s -o NUL -w "%{http_code}" -X POST "$BaseUrl/Checkout/PaymentWebhook" `
    -H "Content-Type: application/json" `
    -d '{"orderId":1,"txnId":"qa","status":"Success","secret":"wrong"}'
Check "R15 legacy webhook route removed" ([int]$webhook -eq 404) "status=$webhook"

# R08 — AVIF asset
$avif = [int](& curl.exe -s -o NUL -w "%{http_code}" "$BaseUrl/user-uploads/products/real/p10-bose-qcgen2.avif")
Check "R08 AVIF" ($avif -eq 200) "status=$avif"

if ($failures -gt 0) {
    Write-Host "$failures check(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host "All E2E fix checks passed." -ForegroundColor Green
