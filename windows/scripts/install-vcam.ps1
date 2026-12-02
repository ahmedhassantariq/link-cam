# Installs and registers the LinkCam virtual camera (run once; it asks for Administrator).
#   Windows 11 -> Media Foundation camera (LinkCamVCam.dll), works in every app incl. the Windows Camera app.
#   Windows 10 -> DirectShow camera (LinkCamDShow.dll 64-bit + LinkCamDShow32.dll 32-bit), works in
#                 Zoom, Teams, Skype, Chrome/Edge (Meet), OBS, Discord...
# Files are copied to C:\Program Files\LinkCam because Windows services/other apps load them.
param(
    [ValidateSet("auto", "mf", "dshow", "both")]
    [string]$Mode = "auto",
    [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "Restarting as Administrator..."
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -NoExit -File `"$PSCommandPath`" -Mode $Mode -Configuration $Configuration"
    exit
}

$isWin11 = [Environment]::OSVersion.Version.Build -ge 22000
if ($Mode -eq "auto") { $Mode = if ($isWin11) { "mf" } else { "dshow" } }
if ($Mode -in @("mf", "both") -and -not $isWin11) {
    Write-Warning "The Media Foundation camera needs Windows 11; installing the DirectShow camera instead."
    $Mode = "dshow"
}

# Works from the repo (after building) and from the release zip (DLLs next to this script).
function Find-Dll([string]$name, [string]$arch) {
    $candidates = @(
        (Join-Path $PSScriptRoot $name),
        (Join-Path $PSScriptRoot "..\$name"),
        (Join-Path $PSScriptRoot "..\build\$arch\$Configuration\$name")
    )
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $found) { throw "$name not found. Build the solution ($arch, $Configuration) first, or run this from the release zip." }
    return $found
}

$target = Join-Path $env:ProgramFiles "LinkCam"
New-Item -ItemType Directory -Force -Path $target | Out-Null
$regsvr64 = Join-Path $env:SystemRoot "System32\regsvr32.exe"
$regsvr32 = Join-Path $env:SystemRoot "SysWOW64\regsvr32.exe"

function Install-Dll([string]$name, [string]$arch, [string]$regsvr) {
    $source = Find-Dll $name $arch
    $dll = Join-Path $target $name
    if (Test-Path $dll) { & $regsvr /s /u $dll | Out-Null }
    try {
        Copy-Item $source $dll -Force
    } catch {
        throw "Couldn't replace $dll (a camera app may be using it). Close Zoom/Teams/browsers and run again."
    }
    Unblock-File $dll
    $p = Start-Process $regsvr -ArgumentList "/s `"$dll`"" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Registering $name failed (regsvr32 exit code $($p.ExitCode))." }
    Write-Host "  registered $dll"
}

if ($Mode -in @("mf", "both")) {
    Write-Host "Installing the Windows 11 virtual camera..."
    Install-Dll "LinkCamVCam.dll" "x64" $regsvr64
}
if ($Mode -in @("dshow", "both")) {
    Write-Host "Installing the DirectShow virtual camera..."
    Install-Dll "LinkCamDShow.dll" "x64" $regsvr64
    if (Test-Path $regsvr32) {
        try { Install-Dll "LinkCamDShow32.dll" "x86" $regsvr32 }
        catch { Write-Warning "32-bit camera not installed ($($_.Exception.Message)). Only 32-bit apps are affected." }
    }
}

Write-Host ""
Write-Host "Done. Start LinkCam.exe; 'LinkCam' will appear as a camera in your meeting apps." -ForegroundColor Green
Write-Host "Restart any meeting app or browser that was already open so it sees the new camera."
