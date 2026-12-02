# Builds the whole Windows solution from the command line (Visual Studio 2022 or later required).
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild not found. Install Visual Studio with 'Desktop development with C++' and '.NET desktop development'." }

$sln = Join-Path $root "LinkCam.sln"
& $msbuild $sln /t:Restore /p:RestorePackagesConfig=true /p:Configuration=$Configuration /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE -ne 0) { throw "Restore failed" }
& $msbuild $sln /t:Build /p:Configuration=$Configuration /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built. App: $root\LinkCam.App\bin\x64\$Configuration\net8.0-windows\LinkCam.exe" -ForegroundColor Green
