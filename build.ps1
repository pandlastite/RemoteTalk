$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "未找到 .NET Framework x64 编译器: $csc"
}

$resDir = Join-Path $root 'Resources'
$distDir = Join-Path $root 'dist'
$srcDir = Join-Path $root 'src'

New-Item -ItemType Directory -Force -Path $resDir, $distDir | Out-Null

# Ensure required resources exist
$remoteImg = Join-Path $resDir 'RemoteControl.jpeg'
$iconPreview = Join-Path $resDir 'AppIcon-preview.png'
$appIcon = Join-Path $resDir 'AppIcon.ico'

if (-not (Test-Path $remoteImg)) {
    Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/pandlastite/RemoteTalk/main/Resources/RemoteControl.jpeg' -OutFile $remoteImg -UseBasicParsing
}
if (-not (Test-Path $iconPreview)) {
    Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/pandlastite/RemoteTalk/main/Resources/AppIcon-preview.png' -OutFile $iconPreview -UseBasicParsing
}
if (-not (Test-Path $appIcon)) {
    throw "缺少图标文件: $appIcon"
}

$outExe = Join-Path $distDir 'RemoteTalk.exe'
$sources = Get-ChildItem -Path $srcDir -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName }

$args = @(
    '/nologo'
    '/platform:x64'
    '/target:winexe'
    '/optimize+'
    '/codepage:65001'
    '/warn:4'
    "/win32icon:$appIcon"
    "/resource:$remoteImg,RemoteControl.jpeg"
    "/resource:$iconPreview,AppIcon-preview.png"
    "/resource:$appIcon,AppIcon.ico"
    '/r:System.dll'
    '/r:System.Core.dll'
    '/r:System.Drawing.dll'
    '/r:System.Windows.Forms.dll'
    '/r:System.Web.Extensions.dll'
    '/r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll'
    '/r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll'
    '/r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.InteropServices.WindowsRuntime.dll'
    '/r:C:\Windows\System32\WinMetadata\Windows.Foundation.winmd'
    '/r:C:\Windows\System32\WinMetadata\Windows.Devices.winmd'
    '/r:C:\Windows\System32\WinMetadata\Windows.Storage.winmd'
    "/out:$outExe"
) + $sources

Write-Host "正在编译 RemoteTalk (Windows x64)..."
& $csc @args
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

$fi = Get-Item $outExe
Write-Host ("编译成功: {0} ({1:N0} 字节)" -f $fi.FullName, $fi.Length)
