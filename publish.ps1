# Build dist\UgreenCam.exe (single file, needs the .NET 10 desktop runtime).
# Usage: powershell -ExecutionPolicy Bypass -File publish.ps1 [-Restart]
param([switch]$Restart)

$ErrorActionPreference = 'Stop'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'User') + ';' + [Environment]::GetEnvironmentVariable('Path', 'Machine')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
$dist = Join-Path $PSScriptRoot 'dist'
$exe = Join-Path $dist 'UgreenCam.exe'

$running = Get-Process UgreenCam -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
if ($running) {
    Write-Host '请先在托盘图标上右键 → 退出 UgreenCam，然后重新运行本脚本。' -ForegroundColor Yellow
    exit 1
}

dotnet publish (Join-Path $PSScriptRoot 'app\UgreenCam') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -o $dist --nologo -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "已发布: $exe  (版本 $((Get-Item $exe).VersionInfo.ProductVersion))" -ForegroundColor Green

if ($Restart) { Start-Process $exe -ArgumentList '--tray' }
