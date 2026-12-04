$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

Write-Host '==> 1/2 Building TaskbarTap (Win11 XAML TAP)...' -ForegroundColor Cyan
dotnet build TaskbarTap\TileDeskTaskbarTap.csproj -c Release --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '==> 2/2 Publishing standalone single-file TileDesk.exe (x64)...' -ForegroundColor Cyan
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

Get-ChildItem $outDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
Write-Host "Done! Standalone single EXE ready at: $outDir\TileDesk.exe" -ForegroundColor Green
