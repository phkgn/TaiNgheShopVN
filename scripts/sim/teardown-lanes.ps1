#Requires -Version 5.1
<#
.SYNOPSIS
    Stops all simulation Kestrel processes listed in .sim-lanes/lanes-manifest.json.
    Use -Clean to also delete .sim-lanes/ cloned DBs and logs.
#>
[CmdletBinding()]
param(
    [switch]$Clean
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$SimRoot = Join-Path $RepoRoot ".sim-lanes"
$ManifestPath = Join-Path $SimRoot "lanes-manifest.json"

if (Test-Path $ManifestPath) {
    $manifest = Get-Content $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($lane in $manifest.lanes) {
        $procId = [int]$lane.pid
        $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
        if ($null -ne $proc) {
            if ($proc.ProcessName -like "dotnet*") {
                Write-Host "[sim] Stopping $($lane.name) (PID $procId, port $($lane.port))..."
                Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue
                $proc.WaitForExit(5000) | Out-Null
            }
            else {
                Write-Warning "[sim] PID $procId is '$($proc.ProcessName)' (not dotnet); skipping."
            }
        }
    }
}
else {
    Write-Host "[sim] No manifest found at $ManifestPath."
}

if ($Clean -and (Test-Path $SimRoot)) {
    Write-Host "[sim] Removing $SimRoot..."
    Remove-Item -Path $SimRoot -Recurse -Force
}

Write-Host "[sim] Teardown complete."
