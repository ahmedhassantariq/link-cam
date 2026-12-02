# Unregisters and removes the LinkCam virtual cameras (asks for Administrator).
$ErrorActionPreference = "Continue"
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -NoExit -File `"$PSCommandPath`""
    exit
}
$target = Join-Path $env:ProgramFiles "LinkCam"
$items = @(
    @{ Name = "LinkCamVCam.dll";    Regsvr = "System32" },
    @{ Name = "LinkCamDShow.dll";   Regsvr = "System32" },
    @{ Name = "LinkCamDShow32.dll"; Regsvr = "SysWOW64" }
)
foreach ($item in $items) {
    $dll = Join-Path $target $item.Name
    if (Test-Path $dll) {
        & (Join-Path $env:SystemRoot "$($item.Regsvr)\regsvr32.exe") /s /u $dll
        Remove-Item $dll -Force -ErrorAction SilentlyContinue
        Write-Host "Removed $dll"
    }
}
Write-Host "Done. If a file couldn't be deleted, close camera apps and run again."
