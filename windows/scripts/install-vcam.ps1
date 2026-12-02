# Installs and registers the LinkCam virtual camera media source (run once, as Administrator).
# The Windows Frame Server services load the DLL, so it must live in a folder every account can read
# (not under C:\Users\...). We copy it to C:\Program Files\LinkCam.
param(
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "Restarting as Administrator..."
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -File `"$PSCommandPath`" -Configuration $Configuration"
    exit
}

if ([Environment]::OSVersion.Version.Build -lt 22000) {
    Write-Warning "The virtual camera needs Windows 11 (MFCreateVirtualCamera). Video preview and audio still work."
}

# Works both from the repo (after building) and from the downloaded release zip (DLL next to this script).
$candidates = @(
    (Join-Path $PSScriptRoot "LinkCamVCam.dll"),
    (Join-Path $PSScriptRoot "..\LinkCamVCam.dll"),
    (Join-Path $PSScriptRoot "..\build\x64\$Configuration\LinkCamVCam.dll")
)
$source = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $source) { throw "LinkCamVCam.dll not found. Build the solution (x64, $Configuration) first, or run this from the release zip." }

$target = Join-Path $env:ProgramFiles "LinkCam"
New-Item -ItemType Directory -Force -Path $target | Out-Null
$dll = Join-Path $target "LinkCamVCam.dll"

# Unregister an older copy first (it may be locked by the Frame Server while a camera app is open).
if (Test-Path $dll) { & regsvr32.exe /s /u $dll | Out-Null }
Copy-Item $source $dll -Force
Unblock-File $dll

$p = Start-Process regsvr32.exe -ArgumentList "/s `"$dll`"" -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "regsvr32 failed with exit code $($p.ExitCode)" }

Write-Host "LinkCam virtual camera installed to $dll" -ForegroundColor Green
Write-Host "Start LinkCam.exe; 'LinkCam' will appear as a camera in Zoom, Teams, Meet and the Camera app."
