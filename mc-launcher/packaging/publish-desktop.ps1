#Requires -Version 5.1
# 把桌面端发布成「单 exe」：
#   1) 正常 publish，得到 MCLauncher.Desktop.exe + 三个 native 库；
#   2) 四个文件压成一个 zip；
#   3) 用 .NET Framework 自带的 csc 把 zip 内嵌进一个小引导器，产出单个 exe。
# 用户只下载这一个文件；首次运行由引导器释放到 %LOCALAPPDATA%\Fangyu\app\<内容标记>\，
# 之后直接复用。
#
# 为什么不用 PublishSingleFile 的 native 内嵌：那个机制解压到 %TEMP%\.net 会让进程在
# host 完成初始化之前退出（15 ms、0x800080A0、无日志），本机实测必挂，旧发布物同样复现。
# 引导器是我们自己的解压逻辑，路径固定且可复用。
[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [string] $Csc = '',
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

$cscPath = if ($Csc) { $Csc } else { Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe' }
if (-not (Test-Path $cscPath)) { throw "找不到 csc.exe（.NET Framework 4.x）：$cscPath" }
$frameworkDir = Split-Path $cscPath -Parent

$publishArguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', "-p:PublishProfile=$profile",
    '-p:DebugType=none', '-p:DebugSymbols=false',
    '-p:CopyOutputSymbolsToPublishDirectory=false', '-p:CopyDebugSymbolFilesFromPackages=false')
if ($Version) { $publishArguments += "-p:Version=$Version" }
if ($Compress) { $publishArguments += '-p:EnableCompressionInSingleFile=true' }
if ($CurseForgeApiKeyFile) {
    if (!(Test-Path -LiteralPath $CurseForgeApiKeyFile -PathType Leaf)) { throw 'CurseForge build credential file is missing.' }
    $publishArguments += "-p:CurseForgeApiKeyFile=$([IO.Path]::GetFullPath($CurseForgeApiKeyFile))"
}
foreach ($source in $RestoreSources) { $publishArguments += @('--source', $source) }

$nativeNames = @('libSkiaSharp.dll', 'av_libglesv2.dll', 'libHarfBuzzSharp.dll')

try {
    # ---- 1. 发布主程序 ----
    $publishDir = Join-Path $staging 'publish'
    & $Dotnet @publishArguments -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }

    $mainExe = Join-Path $publishDir 'MCLauncher.Desktop.exe'
    if (-not (Test-Path $mainExe)) { throw "发布输出里没有 MCLauncher.Desktop.exe。检查 $publishDir" }

    # ---- 2. 打包成一组的 zip ----
    $package = Join-Path $staging 'package'
    New-Item -ItemType Directory -Path $package -Force | Out-Null
    Copy-Item -LiteralPath $mainExe -Destination (Join-Path $package '方隅.exe')
    foreach ($name in $nativeNames) {
        $source = Join-Path $publishDir $name
        if (-not (Test-Path $source)) { throw "发布输出里缺少 $name。检查 $publishDir" }
        Copy-Item -LiteralPath $source -Destination (Join-Path $package $name)
    }
    $payloadZip = Join-Path $staging 'payload.zip'
    Compress-Archive -Path (Join-Path $package '*') -DestinationPath $payloadZip -CompressionLevel Optimal

    # ---- 3. 编译引导器并把 zip 内嵌进去 ----
    $bootSource = Join-Path $PSScriptRoot 'bootstrapper\Program.cs'
    if (-not (Test-Path $bootSource)) { throw "缺少引导器源码：$bootSource" }
    $bootExe = Join-Path $staging '方隅.exe'
    $iconPath = Join-Path $appRoot 'src\Launcher.Desktop\Assets\Brand\fangyu.ico'
    $cscArguments = @('/nologo', '/target:winexe', '/optimize+', "/out:$bootExe",
        "/resource:$payloadZip,Fangyu.Payload.zip")
    if (Test-Path $iconPath) {
        # 不加这个，桌面/资源管理器里显示的就是默认白板图标。
        $cscArguments += "/win32icon:$iconPath"
    }
    else {
        Write-Warning "找不到应用图标：$iconPath —— 引导器将使用默认图标"
    }
    $cscArguments += $bootSource
    foreach ($assembly in @('System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll')) {
        $reference = Join-Path $frameworkDir $assembly
        if (Test-Path $reference) { $cscArguments = @("/r:$reference") + $cscArguments }
    }
    & $cscPath @cscArguments
    if ($LASTEXITCODE -ne 0) { throw '引导器编译失败。' }
    if (-not (Test-Path $bootExe)) { throw '引导器没有产出。' }

    # ---- 4. 输出 ----
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    # 清掉上一轮散装的 native，避免有人误以为还需要它们
    foreach ($name in $nativeNames) {
        $stale = Join-Path $OutputDirectory $name
        if (Test-Path $stale) { Remove-Item $stale -Force }
    }
    $destination = Join-Path $OutputDirectory '方隅.exe'
    Copy-Item -LiteralPath $bootExe -Destination $destination -Force

    $artifact = Get-Item -LiteralPath $destination
    [pscustomobject]@{
        File = $artifact.FullName
        SizeMiB = [Math]::Round($artifact.Length / 1MB, 1)
        PayloadMiB = [Math]::Round((Get-Item $payloadZip).Length / 1MB, 1)
        SHA256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    }
}
finally {
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue }
}
