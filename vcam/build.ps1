# Builds vcam\bin\UgreenVCam.dll with the Visual Studio Build Tools (C++ workload).
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath
if (-not $vs) { throw 'Visual Studio Build Tools (C++) not found' }
New-Item -ItemType Directory -Force "$here\bin", "$here\obj" | Out-Null
$cmd = "`"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul && cl /nologo /std:c++17 /O2 /W3 /EHsc /MT /utf-8 /DUNICODE /D_UNICODE /LD " +
       "`"$here\UgreenVCam.cpp`" /Fo`"$here\obj\\`" /Fe`"$here\bin\UgreenVCam.dll`" " +
       "/link /DEF:`"$here\UgreenVCam.def`" mfplat.lib mfuuid.lib mfsensorgroup.lib advapi32.lib ole32.lib"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
Write-Host "built $here\bin\UgreenVCam.dll"
