# TileDesk 4.0 构建脚本（递归扫描模块化 src 目录，零第三方依赖，产出单文件 exe）
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root 'src'
$out  = Join-Path $root 'build'
$exe  = Join-Path $out 'TileDesk.exe'

New-Item -ItemType Directory -Force -Path $out | Out-Null

$candidates = @()
Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Directory -ErrorAction SilentlyContinue | ForEach-Object {
    $p = Join-Path $_.FullName 'Community\MSBuild\Current\Bin\Roslyn\csc.exe'
    if (Test-Path $p) { $candidates += $p }
    $p2 = Join-Path $_.FullName 'BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
    if (Test-Path $p2) { $candidates += $p2 }
}
$candidates += @(
    'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe',
    'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
)

$csc = $null
foreach ($c in $candidates) { if (Test-Path $c) { $csc = $c; break } }
if (-not $csc) { throw '找不到 Roslyn csc.exe（需要 C# 7.3 支持）' }

Write-Host "编译器: $csc" -ForegroundColor Cyan

$sources = Get-ChildItem $src -Filter '*.cs' -Recurse | ForEach-Object { $_.FullName }
Write-Host ("源码文件: " + $sources.Count + " 个") -ForegroundColor DarkGray

$refs = @(
    'System.dll',
    'System.Core.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll',
    'System.Runtime.Serialization.dll',
    'System.Device.dll',
    'System.Xaml.dll'
) | ForEach-Object { '/r:' + $_ }

$wpfDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$refs += @(
    (Join-Path $wpfDir 'PresentationFramework.dll'),
    (Join-Path $wpfDir 'PresentationCore.dll'),
    (Join-Path $wpfDir 'WindowsBase.dll')
) | Where-Object { Test-Path $_ } | ForEach-Object { '/r:' + $_ }

$winrtRefs = @()
$unionCandidates = @()
$sdkPortable = 'C:\Program Files (x86)\Microsoft SDKs\Portable\v15.0'
if (Test-Path $sdkPortable) {
    $unionCandidates += Get-ChildItem $sdkPortable -Filter 'Windows.winmd' -Recurse -File -ErrorAction SilentlyContinue |
                        Sort-Object Length -Descending | ForEach-Object { $_.FullName }
}
$unionCandidates += @('C:\Program Files (x86)\Windows Kits\10\UnionMetadata\*\Windows.winmd')
$union = $null
foreach ($c in $unionCandidates) {
    $hit = Get-Item $c -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($hit) { $union = $hit.FullName; break }
}
$winMeta = Join-Path $env:WINDIR 'System32\WinMetadata\Windows.Media.winmd'
$facades = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\Facades'
$winRtAsm = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll'

if ($union -and (Test-Path $winMeta) -and (Test-Path $winRtAsm)) {
    $winrtRefs += '/r:' + $union
    $winrtRefs += '/r:' + $winMeta
    if (Test-Path (Join-Path $facades 'System.Runtime.dll')) {
        $winrtRefs += '/r:' + (Join-Path $facades 'System.Runtime.dll')
        $winrtRefs += '/r:' + (Join-Path $facades 'System.Runtime.InteropServices.WindowsRuntime.dll')
    }
    $winrtRefs += '/r:' + $winRtAsm
    Write-Host "WinRT: $union" -ForegroundColor DarkGray
} else {
    Write-Host "警告：未找到 WinRT 元数据，已降级编译" -ForegroundColor Yellow
    $winrtRefs += '/define:TILEDESK_NO_WINRT'
}

$cscArgs = @(
    '/nologo',
    '/target:winexe',
    '/platform:x64',
    '/optimize+',
    '/langversion:7.3',
    '/warn:4',
    '/nowarn:1591',
    ('/win32manifest:' + (Join-Path $src 'app.manifest')),
    ('/out:' + $exe)
)
$iconPath = Join-Path $src 'app.ico'
if (Test-Path $iconPath) {
    $cscArgs += ('/win32icon:' + $iconPath)
    $cscArgs += ('/resource:' + $iconPath + ',TileDesk.app.ico')
}
$iconPngPath = Join-Path $src 'app-icon.png'
if (Test-Path $iconPngPath) {
    $cscArgs += ('/resource:' + $iconPngPath + ',TileDesk.app-icon.png')
}
$settingsBgPath = Join-Path $src 'settings-bg.jpg'
if (Test-Path $settingsBgPath) {
    $cscArgs += ('/resource:' + $settingsBgPath + ',TileDesk.settings-bg.jpg')
}
$cscArgs += $refs + $winrtRefs + $sources

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

Write-Host "构建成功 -> $exe" -ForegroundColor Green

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
Copy-Item $exe (Join-Path $dist 'TileDesk.exe') -Force

$verFile = Join-Path $src 'Version.cs'
$ver = '4.0.0'
if (Test-Path $verFile) {
    $m = [regex]::Match((Get-Content $verFile -Raw), 'Text\s*=\s*"([^"]+)"')
    if ($m.Success) { $ver = $m.Groups[1].Value }
}
$verExe = Join-Path $dist ("TileDesk-v" + $ver + ".exe")
Copy-Item $exe $verExe -Force

$fileVer = (Get-Item $exe).VersionInfo.FileVersion
if ($fileVer -and -not $fileVer.StartsWith($ver)) {
    throw "版本号不一致: AssemblyInfo=$fileVer vs Version.cs=$ver"
}
Write-Host "版本核对通过: v$ver (文件大小 $([math]::Round((Get-Item $exe).Length / 1KB, 1)) KB)" -ForegroundColor Cyan
