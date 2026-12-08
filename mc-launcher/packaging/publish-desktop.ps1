#Requires -Version 5.1
[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [string] $OutputDirectory = '',
    [string[]] $RestoreSources = @(),
    [string] $Version = '',
    [switch] $Lean,
    [switch] $Compress,
    [string] $CurseForgeApiKeyFile = ''
)
$ErrorActionPreference = 'Stop'
$appRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $appRoot 'dist\desktop-win-x64'
}
$project = Join-Path $appRoot 'src\Launcher.Desktop\Launcher.Desktop.csproj'
$staging = Join-Path $appRoot ('scratch\publish-desktop-' + [Guid]::NewGuid().ToString('N'))
$profile = if ($Lean) { 'WindowsLean' } else { 'WindowsSingleFile' }
$publishArguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', "-p:PublishProfile=$profile",
    '-p:DebugType=none', '-p:DebugSymbols=false',
    '-p:CopyOutputSymbolsToPublishDirectory=false', '-p:CopyDebugSymbolFilesFromPackages=false', '-o', $staging)
if ($Version) { $publishArguments += "-p:Version=$Version" }
if ($Compress) { $publishArguments += '-p:EnableCompressionInSingleFile=true' }
if ($CurseForgeApiKeyFile) {
    if (!(Test-Path -LiteralPath $CurseForgeApiKeyFile -PathType Leaf)) { throw 'CurseForge build credential file is missing.' }
    $publishArguments += "-p:CurseForgeApiKeyFile=$([IO.Path]::GetFullPath($CurseForgeApiKeyFile))"
}
foreach ($source in $RestoreSources) { $publishArguments += @('--source', $source) }
& $Dotnet @publishArguments
if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
$files = @(Get-ChildItem -LiteralPath $staging -File -Recurse)

# native 库不再内嵌（见 WindowsSingleFile.pubxml 的注释）：内嵌后运行时解压会让进程在
# host 初始化前退出。现在的产物是 exe + 三个 native，允许集合之外的文件一律报错。
$nativeNames = @('libSkiaSharp.dll', 'av_libglesv2.dll', 'libHarfBuzzSharp.dll')
$exe = $files | Where-Object { $_.Name -eq 'MCLauncher.Desktop.exe' }
if (-not $exe) {
    throw "发布输出里找不到 MCLauncher.Desktop.exe。检查 $staging"
}
$unexpected = @($files | Where-Object { $_.Name -ne 'MCLauncher.Desktop.exe' -and $nativeNames -notcontains $_.Name })
if ($unexpected.Count -gt 0) {
    throw ("发布输出里有未预期的文件：" + (($unexpected | ForEach-Object { $_.Name }) -join ', ') + "。检查 $staging")
}
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$destination = Join-Path $OutputDirectory '方隅.exe'
Copy-Item -LiteralPath $exe.FullName -Destination $destination -Force
foreach ($name in $nativeNames) {
    $native = $files | Where-Object { $_.Name -eq $name }
    if ($native) { Copy-Item -LiteralPath $native.FullName -Destination (Join-Path $OutputDirectory $name) -Force }
}
$artifact = Get-Item -LiteralPath $destination
[pscustomobject]@{
    File = $artifact.FullName
    SizeMiB = [Math]::Round($artifact.Length / 1MB, 1)
    CompanionFiles = @($nativeNames | Where-Object { Test-Path (Join-Path $OutputDirectory $_) }).Count
    SHA256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
}
