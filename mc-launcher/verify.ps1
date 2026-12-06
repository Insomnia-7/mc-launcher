# 统一门禁：build + Desktop.Checks 默认 / --home / --startup-native + Core.Checks
# 用法：pwsh -File verify.ps1 [-DataRoot <目录>]
param([string]$DataRoot = "")
$ErrorActionPreference = "Stop"
$dotnet = "D:\dotnet\dotnet.exe"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $DataRoot) { $DataRoot = Join-Path $env:TEMP ("fangyu-verify-" + [guid]::NewGuid().ToString("N")) }
New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
$results = @()
function Run-Step([string]$name, [string[]]$argv) {
  Write-Host "=== $name ===" -ForegroundColor Cyan
  $sw = [Diagnostics.Stopwatch]::StartNew()
  & $dotnet @argv
  $code = $LASTEXITCODE
  $sw.Stop()
  $results += [pscustomobject]@{ Step = $name; Exit = $code; Seconds = [math]::Round($sw.Elapsed.TotalSeconds,1) }
  if ($code -ne 0) { Write-Host "FAILED: $name (exit $code)" -ForegroundColor Red }
}
Run-Step "build" @("build", (Join-Path $here "tests/Desktop.Checks/Desktop.Checks.csproj"), "-c", "Release", "-m:1", "-v", "m")
$desk = Join-Path $here "tests/Desktop.Checks/bin/Release/net10.0/Desktop.Checks.dll"
Run-Step "desktop-default" @($desk, (Join-Path $DataRoot "default"))
Run-Step "desktop-home" @($desk, (Join-Path $DataRoot "home"), "--home")
Run-Step "desktop-startup-native" @($desk, (Join-Path $DataRoot "startup"), "--startup-native")
Run-Step "build-core" @("build", (Join-Path $here "tests/Core.Checks/Core.Checks.csproj"), "-c", "Release", "-m:1", "-v", "m")
$core = Join-Path $here "tests/Core.Checks/bin/Release/net10.0/Core.Checks.dll"
Run-Step "core" @($core, (Join-Path $DataRoot "core"))
Write-Host ""
$results | Format-Table -AutoSize
$bad = @($results | Where-Object { $_.Exit -ne 0 })
if ($bad.Count -gt 0) { Write-Host "VERIFY FAILED: $($bad.Count) step(s)" -ForegroundColor Red; exit 1 }
Write-Host "VERIFY OK" -ForegroundColor Green
exit 0