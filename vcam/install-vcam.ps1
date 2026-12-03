# Installs (or with -Uninstall removes) the UGREEN virtual camera media source. Needs admin.
# The Frame Server service (LocalService) must be able to read the DLL and it must be registered in HKLM,
# so the DLL is copied to Program Files and registered with regsvr32.
param([switch]$Uninstall, [string]$Source = (Join-Path $PSScriptRoot 'UgreenVCam.dll'))
$ErrorActionPreference = 'Stop'
$dir = Join-Path $env:ProgramFiles 'UgreenCam'
$dll = Join-Path $dir 'UgreenVCam.dll'
$data = Join-Path $env:ProgramData 'UgreenCam'
$log = Join-Path $data 'install.log'
New-Item -ItemType Directory -Force $data | Out-Null
Start-Transcript -Path $log -Force | Out-Null
try {
    # The DLL may be loaded by the camera services: stop them so the file can be replaced.
    foreach ($s in 'FrameServerMonitor', 'FrameServer') {
        if ((Get-Service $s -ErrorAction SilentlyContinue).Status -eq 'Running') { Stop-Service $s -Force -ErrorAction SilentlyContinue }
    }
    if (Test-Path $dll) {
        & regsvr32.exe /s /u $dll | Out-Null
        try { Remove-Item $dll -Force } catch { Rename-Item $dll "$dll.old-$([DateTime]::Now.Ticks)" -Force }
    }
    Get-ChildItem $dir -Filter '*.old-*' -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
    if ($Uninstall) { Write-Host 'uninstalled'; return }

    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item $Source $dll -Force
    Unblock-File $dll -ErrorAction SilentlyContinue
    # Log folder writable by the services and the user.
    & icacls.exe $data /grant '*S-1-5-19:(OI)(CI)M' '*S-1-5-11:(OI)(CI)M' /T /Q | Out-Null
    $p = Start-Process regsvr32.exe -ArgumentList '/s', "`"$dll`"" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "regsvr32 failed: $($p.ExitCode)" }
    Write-Host "installed $dll"
}
finally { Stop-Transcript | Out-Null }
