# 统一门禁：build + Desktop.Checks 默认 / --home / --startup-native + Core.Checks
# 用法：pwsh -File verify.ps1 [-DataRoot <目录>]
# 失败时以非 0 退出；每个用例的数据根子目录会先清空，避免复用旧数据导致误报。
param([string]$DataRoot = "")
$ErrorActionPreference = "Stop"
$dotnet = "D:\dotnet\dotnet.exe"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $DataRoot) { $DataRoot = Join-Path $env:TEMP ("fangyu-verify-" + [guid]::NewGuid().ToString("N")) }
New-Item -ItemType Directory -Force -Path $DataRoot | Out-Null
$script:results = @()
function Run-Step([string]$name, [string[]]$argv, [string]$dataDir = "") {
  Write-Host "=== $name ===" -ForegroundColor Cyan
  if ($dataDir -and (Test-Path $dataDir)) { Remove-Item -Recurse -Force $dataDir }
  $sw = [Diagnostics.Stopwatch]::StartNew()
  & $dotnet @argv
  $code = $LASTEXITCODE
  $sw.Stop()
  $script:results += [pscustomobject]@{ Step = $name; Exit = $code; Seconds = [math]::Round($sw.Elapsed.TotalSeconds,1) }
  if ($code -ne 0) { Write-Host "FAILED: $name (exit $code)" -ForegroundColor Red }
}
$deskProj = Join-Path $here "tests/Desktop.Checks/Desktop.Checks.csproj"
$coreProj = Join-Path $here "tests/Core.Checks/Core.Checks.csproj"
$desk = Join-Path $here "tests/Desktop.Checks/bin/Release/net10.0/Desktop.Checks.dll"
$core = Join-Path $here "tests/Core.Checks/bin/Release/net10.0/Core.Checks.dll"
Run-Step "build-desktop" @("build", $deskProj, "-c", "Release", "-m:1", "-v", "m")
Run-Step "desktop-default" @($desk, (Join-Path $DataRoot "default")) (Join-Path $DataRoot "default")
Run-Step "desktop-home" @($desk, (Join-Path $DataRoot "home"), "--home") (Join-Path $DataRoot "home")
Run-Step "desktop-startup-native" @($desk, (Join-Path $DataRoot "startup"), "--startup-native") (Join-Path $DataRoot "startup")
Run-Step "desktop-palette" @($desk, (Join-Path $DataRoot "palette"), "--palette") (Join-Path $DataRoot "palette")
Run-Step "desktop-legacy-vm" @($desk, (Join-Path $DataRoot "legacy-vm"), "--legacy-vm") (Join-Path $DataRoot "legacy-vm")
Run-Step "build-core" @("build", $coreProj, "-c", "Release", "-m:1", "-v", "m")
Run-Step "core" @($core, (Join-Path $DataRoot "core")) (Join-Path $DataRoot "core")
Write-Host ""
$script:results | Format-Table -AutoSize
$bad = @($script:results | Where-Object { $_.Exit -ne 0 })
if ($bad.Count -gt 0) {
  Write-Host "VERIFY FAILED: $($bad.Count) step(s) -> $(($bad | ForEach-Object { $_.Step }) -join ', ')" -ForegroundColor Red
  exit 1
}
if ($script:results.Count -lt 8) { Write-Host "VERIFY FAILED: 只跑了 $($script:results.Count) 步" -ForegroundColor Red; exit 1 }
Write-Host "VERIFY OK" -ForegroundColor Green
exit 0