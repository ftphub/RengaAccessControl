param([string]$RengaPath = "C:\Program Files\Renga Professional", [ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
if (Get-Process Renga -ErrorAction SilentlyContinue) { throw 'Close Renga before installing' }
if (!(Test-Path "$RengaPath\Renga.exe")) { throw "Renga.exe not found: $RengaPath" }
$source = "$PSScriptRoot\_build\$Configuration\RengaAccessControl"
if (!(Test-Path "$source\RengaAccessControl.dll")) { throw 'Build the solution in Visual Studio first' }
$destination = Join-Path $RengaPath 'Plugins\RengaAccessControl'
New-Item -ItemType Directory -Force $destination | Out-Null
Copy-Item "$source\*" $destination -Recurse -Force
Write-Host "Installed: $destination" -ForegroundColor Green
