#Requires -Version 5.1
<#
.SYNOPSIS
    Bootstraps 7 isolated simulation lanes (Lane 0 for Antigravity UI + Lanes 1..6 for OpenCode 20 agents).
    Never modifies TaiNgheVN.Web/TaiNgheVN.db (Golden DB).
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$Hold,
    [int]$HealthTimeoutSeconds = 45
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$WebDir = Join-Path $RepoRoot "TaiNgheVN.Web"
$WebCsproj = Join-Path $WebDir "TaiNgheVN.Web.csproj"
$GoldenDb = Join-Path $WebDir "TaiNgheVN.db"
$SimRoot = Join-Path $RepoRoot ".sim-lanes"
$ManifestPath = Join-Path $SimRoot "lanes-manifest.json"
$SeederScript = Join-Path $PSScriptRoot "seed-lane-db.py"

if (-not (Test-Path $GoldenDb)) {
    throw "Golden DB not found at $GoldenDb"
}

function Get-Sha256Shared([string]$Path) {
    $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $bytes = $sha.ComputeHash($fs)
            return ([System.BitConverter]::ToString($bytes) -replace "-", "")
        }
        finally { $sha.Dispose() }
    }
    finally { $fs.Dispose() }
}

$BeforeHash = Get-Sha256Shared -Path $GoldenDb
Write-Host "[sim] Golden DB SHA256 (before): $BeforeHash"

# Stop any previously running simulation lanes
if (Test-Path $ManifestPath) {
    Write-Host "[sim] Existing manifest found, stopping previous lane processes..."
    & (Join-Path $PSScriptRoot "teardown-lanes.ps1")
}

if (-not $SkipBuild) {
    Write-Host "[sim] Building TaiNgheVN.Web (Debug)..."
    & dotnet build $WebCsproj -c Debug --no-restore
    if ($LASTEXITCODE -ne 0) {
        Write-Host "[sim] --no-restore failed, retrying with restore..."
        & dotnet build $WebCsproj -c Debug
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build failed with exit code $LASTEXITCODE"
        }
    }
}

$AppDll = Join-Path $WebDir "bin\Debug\net8.0\TaiNgheVN.Web.dll"
if (-not (Test-Path $AppDll)) {
    throw "Built assembly not found at $AppDll"
}

New-Item -ItemType Directory -Force -Path $SimRoot | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot "test-results\sim-functional") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $RepoRoot "test-results\sim-ui\screenshots") | Out-Null

$LaneSpecs = @(
    @{ id = 0; name = "lane-0"; port = 5100; role = "ui-track";             rateLimit = "false" },
    @{ id = 1; name = "lane-1"; port = 5101; role = "functional-read";      rateLimit = "false" },
    @{ id = 2; name = "lane-2"; port = 5102; role = "functional-auth-cart"; rateLimit = "false" },
    @{ id = 3; name = "lane-3"; port = 5103; role = "functional-commerce";  rateLimit = "false" },
    @{ id = 4; name = "lane-4"; port = 5104; role = "functional-cross-role";rateLimit = "false" },
    @{ id = 5; name = "lane-5"; port = 5105; role = "functional-backoffice";rateLimit = "false" },
    @{ id = 6; name = "lane-6"; port = 5106; role = "functional-security";  rateLimit = "true"  }
)

$EnvKeys = @(
    "ASPNETCORE_ENVIRONMENT",
    "ASPNETCORE_URLS",
    "ConnectionStrings__DefaultConnection",
    "DataProtection__KeysPath",
    "RateLimiting__Enabled"
)

$ManifestLanes = @()

foreach ($spec in $LaneSpecs) {
    $laneDir = Join-Path $SimRoot $spec.name
    $dpKeysDir = Join-Path $laneDir "dpkeys"
    $laneDb = Join-Path $laneDir "TaiNgheVN.db"
    $stdoutLog = Join-Path $laneDir "stdout.log"
    $stderrLog = Join-Path $laneDir "stderr.log"

    New-Item -ItemType Directory -Force -Path $dpKeysDir | Out-Null

    Write-Host "[sim] Cloning & seeding $($spec.name) (port $($spec.port), RateLimiting=$($spec.rateLimit))..."
    $seedJson = & python $SeederScript --source $GoldenDb --dest $laneDb --lane $spec.id
    if ($LASTEXITCODE -ne 0) {
        throw "seed-lane-db.py failed for $($spec.name)"
    }
    $seedData = $seedJson | ConvertFrom-Json

    # Save current env vars, set per-lane env vars, start process, then restore
    $savedEnv = @{}
    foreach ($k in $EnvKeys) {
        $savedEnv[$k] = [Environment]::GetEnvironmentVariable($k, "Process")
    }

    try {
        $baseUrl = "http://127.0.0.1:$($spec.port)"
        [Environment]::SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development", "Process")
        [Environment]::SetEnvironmentVariable("ASPNETCORE_URLS", $baseUrl, "Process")
        [Environment]::SetEnvironmentVariable("ConnectionStrings__DefaultConnection", "Data Source=$laneDb", "Process")
        [Environment]::SetEnvironmentVariable("DataProtection__KeysPath", $dpKeysDir, "Process")
        [Environment]::SetEnvironmentVariable("RateLimiting__Enabled", $spec.rateLimit, "Process")

        $proc = Start-Process -FilePath "dotnet" `
            -ArgumentList @("`"$AppDll`"", "--contentRoot", "`"$WebDir`"") `
            -WorkingDirectory $WebDir `
            -RedirectStandardOutput $stdoutLog `
            -RedirectStandardError $stderrLog `
            -WindowStyle Hidden `
            -PassThru
    }
    finally {
        foreach ($k in $EnvKeys) {
            [Environment]::SetEnvironmentVariable($k, $savedEnv[$k], "Process")
        }
    }

    $ManifestLanes += [ordered]@{
        lane_id              = $spec.id
        name                 = $spec.name
        role                 = $spec.role
        port                 = $spec.port
        base_url             = "http://127.0.0.1:$($spec.port)"
        rate_limiting_enabled = ($spec.rateLimit -eq "true")
        pid                  = $proc.Id
        db_path              = $laneDb
        stdout_log           = $stdoutLog
        stderr_log           = $stderrLog
        accounts             = $seedData.accounts
        fixtures             = $seedData.fixtures
    }
}

Write-Host "[sim] Polling /health on all 7 lanes (timeout ${HealthTimeoutSeconds}s)..."
$deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
$healthy = @{}

while ($healthy.Count -lt $ManifestLanes.Count -and (Get-Date) -lt $deadline) {
    foreach ($lane in $ManifestLanes) {
        if ($healthy.ContainsKey($lane.name)) { continue }
        $aliveProc = Get-Process -Id $lane.pid -ErrorAction SilentlyContinue
        if ($null -eq $aliveProc) {
            Write-Warning "[sim] $($lane.name) (PID $($lane.pid)) exited prematurely!"
            break
        }
        try {
            $resp = Invoke-WebRequest -Uri "$($lane.base_url)/health" -TimeoutSec 2 -UseBasicParsing -ErrorAction Stop
            if ($resp.StatusCode -eq 200) {
                $healthy[$lane.name] = $true
                Write-Host "[sim]   OK: $($lane.name) -> $($lane.base_url)/health (PID $($lane.pid))"
            }
        }
        catch {
            # Still booting
        }
    }
    if ($healthy.Count -lt $ManifestLanes.Count) {
        Start-Sleep -Milliseconds 500
    }
}

if ($healthy.Count -lt $ManifestLanes.Count) {
    foreach ($lane in $ManifestLanes) {
        if (-not $healthy.ContainsKey($lane.name)) {
            Write-Warning "[sim] FAILED: $($lane.name) ($($lane.base_url)) did not become healthy."
            if (Test-Path $lane.stderr_log) {
                Write-Warning "--- stderr ($($lane.name)) ---"
                Get-Content $lane.stderr_log -Tail 30 | Write-Warning
            }
            if (Test-Path $lane.stdout_log) {
                Write-Warning "--- stdout ($($lane.name)) ---"
                Get-Content $lane.stdout_log -Tail 30 | Write-Warning
            }
        }
    }
    throw "One or more simulation lanes failed health check."
}

$AfterHash = Get-Sha256Shared -Path $GoldenDb
if ($BeforeHash -ne $AfterHash) {
    throw "CRITICAL: Golden DB SHA256 changed! Before=$BeforeHash After=$AfterHash"
}
Write-Host "[sim] Golden DB SHA256 verified unchanged: $AfterHash"

$Manifest = [ordered]@{
    generated_at_utc = (Get-Date).ToUniversalTime().ToString("o")
    golden_db        = $GoldenDb
    golden_db_sha256 = $AfterHash
    lanes            = $ManifestLanes
}

$jsonOut = $Manifest | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText($ManifestPath, $jsonOut, (New-Object System.Text.UTF8Encoding $false))
Write-Host "[sim] Manifest written to $ManifestPath"
Write-Host "[sim] All 7 lanes are READY."

if ($Hold) {
    Write-Host "[sim] Holding daemon alive for simulation lanes..."
    while ($true) { Start-Sleep -Seconds 30 }
}
