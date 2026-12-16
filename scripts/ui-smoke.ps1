param(
    [string]$BaseUrl = "http://localhost:5037",
    [string]$OutDir = "C:\Users\khang\AppData\Local\Temp\opencode\tnvn-shots"
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$checks = @(
    @{ Path = "/"; Expect = 200 },
    @{ Path = "/Home"; Expect = 200 },
    @{ Path = "/Products"; Expect = 200 },
    @{ Path = "/Products/Details/1"; Expect = 200 },
    @{ Path = "/Cart"; Expect = 200 },
    @{ Path = "/Compare"; Expect = 200 },
    @{ Path = "/Wishlist"; Expect = 302 },
    @{ Path = "/Account/Login"; Expect = 200 },
    @{ Path = "/Account/Register"; Expect = 200 },
    @{ Path = "/Account/Profile"; Expect = 302 },
    @{ Path = "/Checkout"; Expect = 302 },
    @{ Path = "/Home/About"; Expect = 200 },
    @{ Path = "/Home/Faq"; Expect = 200 },
    @{ Path = "/Home/Privacy"; Expect = 200 },
    @{ Path = "/Home/ShippingPolicy"; Expect = 200 },
    @{ Path = "/Home/ReturnPolicy"; Expect = 200 },
    @{ Path = "/sitemap.xml"; Expect = 200 },
    @{ Path = "/api/products"; Expect = 200 },
    @{ Path = "/api/products/1"; Expect = 200 },
    @{ Path = "/api/suggest?q=sony"; Expect = 200 },
    @{ Path = "/Admin"; Expect = 302 },
    @{ Path = "/Admin/Orders"; Expect = 302 },
    @{ Path = "/design-system.html"; Expect = 200 }
)

$failures = 0
$rows = foreach ($check in $checks) {
    try {
        $status = [int](& curl.exe -s -o NUL -w "%{http_code}" --max-time 15 ($BaseUrl + $check.Path))
    }
    catch {
        $status = 0
    }
    $ok = $status -eq $check.Expect
    if (-not $ok) { $failures++ }
    [pscustomobject]@{
        Route = $check.Path
        Expected = $check.Expect
        Actual = $status
        Result = if ($ok) { "PASS" } else { "FAIL" }
    }
}

$rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

$edge = "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
if (Test-Path $edge) {
    $pages = @(
        @{ Name = "home"; Url = "/Home" },
        @{ Name = "products"; Url = "/Products" },
        @{ Name = "detail"; Url = "/Products/Details/1" },
        @{ Name = "login"; Url = "/Account/Login" },
        @{ Name = "cart"; Url = "/Cart" },
        @{ Name = "compare"; Url = "/Compare" },
        @{ Name = "design-system"; Url = "/design-system.html" }
    )
    foreach ($page in $pages) {
        $file = Join-Path $OutDir ("smoke-{0}.png" -f $page.Name)
        try {
            & $edge --headless=new --disable-gpu --hide-scrollbars --window-size=1440,1100 --screenshot=$file ($BaseUrl + $page.Url) 2>$null | Out-Null
        }
        catch { }
    }
    Write-Host "Screenshots saved to $OutDir" -ForegroundColor Cyan
}

if ($failures -gt 0) {
    Write-Host "$failures route(s) failed." -ForegroundColor Red
    exit 1
}

Write-Host "All routes passed." -ForegroundColor Green
