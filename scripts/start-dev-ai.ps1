<#
.SYNOPSIS
    Khoi dong nhanh full-stack TaiNgheShopVN Agentic RAG (Ollama bge-m3 + Qdrant 6333 + MS SQL Server / SQLite + Web).
.EXAMPLE
    .\scripts\start-dev-ai.ps1
    .\scripts\start-dev-ai.ps1 -UseSqlite
    .\scripts\start-dev-ai.ps1 -Url "http://127.0.0.1:5199"
#>
param(
    [string]$Url = "http://127.0.0.1:5199",
    [switch]$UseSqlite,
    [string]$QdrantDir = $(if ($env:QDRANT_DIR) { $env:QDRANT_DIR } else { Join-Path $env:USERPROFILE ".local\qdrant" })
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

function Test-TcpPort {
    param([string]$HostName, [int]$Port)
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $async = $client.BeginConnect($HostName, $Port, $null, $null)
        $connected = $async.AsyncWaitHandle.WaitOne(500, $false)
        if ($connected) { $client.EndConnect($async) }
        $client.Close()
        return $connected
    } catch {
        return $false
    }
}

Write-Host "=== TaiNgheShopVN — Agentic RAG Local Launcher ===" -ForegroundColor Cyan

# 1. Check SQL Server (unless -UseSqlite)
if (-not $UseSqlite) {
    $sqlSvc = Get-Service -Name 'MSSQL$SQLEXPRESS' -ErrorAction SilentlyContinue
    if ($null -eq $sqlSvc) {
        Write-Warning "Khong tim thay service MSSQL`$SQLEXPRESS. Hay dam bao DefaultConnection trong appsettings.Development.json tro dung SQL Server cua ban, hoac chay lai voi -UseSqlite."
    } elseif ($sqlSvc.Status -ne "Running") {
        Write-Host "[SQL Server] MSSQL`$SQLEXPRESS dang dung — thu khoi dong..." -ForegroundColor Yellow
        try {
            Start-Service 'MSSQL$SQLEXPRESS' -ErrorAction Stop
            Write-Host "[SQL Server] Da khoi dong MSSQL`$SQLEXPRESS." -ForegroundColor Green
        } catch {
            Write-Warning "Khong the tu bat MSSQL`$SQLEXPRESS (can quyen Administrator). Hay mo services.msc bam Start, hoac chay lai voi -UseSqlite."
        }
    } else {
        Write-Host "[SQL Server] MSSQL`$SQLEXPRESS dang chay." -ForegroundColor Green
    }
} else {
    $env:DatabaseProvider = "Sqlite"
    $env:ConnectionStrings__DefaultConnection = "Data Source=TaiNgheVN.db"
    Write-Host "[Database] Chay che do SQLite (TaiNgheVN.db)." -ForegroundColor Yellow
}

# 2. Check / start Ollama (port 11434)
if (Test-TcpPort -HostName "127.0.0.1" -Port 11434) {
    Write-Host "[Ollama] Da chay tren port 11434." -ForegroundColor Green
} elseif (Get-Command ollama -ErrorAction SilentlyContinue) {
    Write-Host "[Ollama] Dang khoi dong ollama serve..." -ForegroundColor Yellow
    Start-Process -FilePath "ollama" -ArgumentList "serve" -WindowStyle Hidden
    for ($i = 0; $i -lt 15; $i++) {
        Start-Sleep -Seconds 1
        if (Test-TcpPort -HostName "127.0.0.1" -Port 11434) { break }
    }
    if (Test-TcpPort -HostName "127.0.0.1" -Port 11434) {
        Write-Host "[Ollama] Da san sang tren port 11434." -ForegroundColor Green
    } else {
        Write-Warning "[Ollama] Chua phan hoi tren port 11434 — web se tu fallback SQL."
    }
} else {
    Write-Warning "[Ollama] Khong tim thay lenh 'ollama' trong PATH — web se tu fallback SQL."
}

# 3. Check / start Qdrant (port 6333)
if (Test-TcpPort -HostName "127.0.0.1" -Port 6333) {
    Write-Host "[Qdrant] Da chay tren port 6333." -ForegroundColor Green
} else {
    $qdrantExe = Join-Path $QdrantDir "qdrant.exe"
    if (Test-Path $qdrantExe) {
        Write-Host "[Qdrant] Dang khoi dong $qdrantExe..." -ForegroundColor Yellow
        Start-Process -FilePath $qdrantExe -WorkingDirectory $QdrantDir -WindowStyle Hidden
        for ($i = 0; $i -lt 10; $i++) {
            Start-Sleep -Seconds 1
            if (Test-TcpPort -HostName "127.0.0.1" -Port 6333) { break }
        }
        if (Test-TcpPort -HostName "127.0.0.1" -Port 6333) {
            Write-Host "[Qdrant] Da san sang tren port 6333." -ForegroundColor Green
        } else {
            Write-Warning "[Qdrant] Chua phan hoi tren port 6333 — web se tu fallback SQL."
        }
    } else {
        Write-Warning "[Qdrant] Khong tim thay qdrant.exe tai '$qdrantExe'. Dat QDRANT_DIR hoac tai ban Windows tu https://github.com/qdrant/qdrant/releases (web van chay voi SQL fallback)."
    }
}

# 4. Launch TaiNgheVN.Web
$env:ASPNETCORE_ENVIRONMENT = "Development"
$webProject = Join-Path $repoRoot "TaiNgheVN.Web\TaiNgheVN.Web.csproj"
Write-Host "[Web] Khoi dong TaiNgheVN.Web tai $Url ..." -ForegroundColor Cyan
dotnet run --project $webProject --urls $Url
