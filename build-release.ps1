$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"
$version = "v1.0.0"

Write-Host "[1/5] Stopping running SeewoInkBoard instances..."
Get-Process SeewoInkBoard* -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Path $dist | Out-Null

Write-Host "[2/5] Publishing Single-File EXE (self-contained win-x64)..."
dotnet publish "$root\SeewoInkBoard.csproj" -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false -o "$dist\single"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$dist\single\SeewoInkBoard.exe" "$dist\SeewoInkBoard-$version-win-x64-SingleFile.exe" -Force

Write-Host "[3/5] Publishing Portable ZIP (self-contained win-x64)..."
dotnet publish "$root\SeewoInkBoard.csproj" -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o "$dist\portable"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Compress-Archive -Path "$dist\portable\*" -DestinationPath "$dist\SeewoInkBoard-$version-win-x64-Portable.zip" -CompressionLevel Optimal -Force

Write-Host "[4/5] Building Self-Written WPF Installer EXE..."
dotnet publish "$root\Installer\SeewoInkBoardSetup.csproj" -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None -p:DebugSymbols=false -o "$dist\setup"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$dist\setup\SeewoInkBoardSetup.exe" "$dist\SeewoInkBoard-$version-win-x64-Setup.exe" -Force

Write-Host "[5/5] Done! Release artifacts:"
Get-ChildItem "$dist\SeewoInkBoard-$version-*" | Select-Object Name, @{Name='SizeMB';Expression={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
