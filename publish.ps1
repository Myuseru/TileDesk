$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

Write-Host '==> 1/3 Building TaskbarTap (Win11 XAML TAP)...' -ForegroundColor Cyan
dotnet build TaskbarTap\TileDeskTaskbarTap.csproj -c Release --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '==> 2/3 Publishing single-file TileDesk (x64)...' -ForegroundColor Cyan
$outDir = Join-Path $PSScriptRoot 'dist'
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
dotnet publish TileDesk.csproj -c Release -p:Platform=x64 -o $outDir `
    -p:SelfContained=false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:WindowsAppSDKSingleFileVerifyConfiguration=false `
    --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '==> 3/3 Copying WinUI 3 XAML resource stubs...' -ForegroundColor Cyan
$binDir = Join-Path $PSScriptRoot 'bin\x64\Release\net8.0-windows10.0.22621.0\win-x64'
Copy-Item (Join-Path $binDir 'App.xbf'), (Join-Path $binDir 'TileDesk.pri') $outDir -Force

Get-ChildItem $outDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
Write-Host "Done! Output ready at: $outDir" -ForegroundColor Green
