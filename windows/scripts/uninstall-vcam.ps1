# Unregisters and removes the LinkCam virtual camera media source (run as Administrator).
$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -File `"$PSCommandPath`""
    exit
}
$dll = Join-Path $env:ProgramFiles "LinkCam\LinkCamVCam.dll"
if (Test-Path $dll) {
    & regsvr32.exe /s /u $dll
    Remove-Item $dll -Force -ErrorAction SilentlyContinue
    Write-Host "Removed $dll (if it was in use, close camera apps and run again)."
} else {
    Write-Host "Nothing to remove."
}
