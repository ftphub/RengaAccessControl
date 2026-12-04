param([string]$SdkPath = "$PSScriptRoot\sdk", [ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$SdkPath = (Resolve-Path $SdkPath).Path
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (!(Test-Path $vswhere)) { throw 'Visual Studio not found' }
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' | Select-Object -First 1
if (!$msbuild) { throw 'MSBuild x64 not found' }
& $msbuild "$PSScriptRoot\RengaAccessControl.sln" /restore /t:Rebuild "/p:Configuration=$Configuration" /p:Platform=x64 "/p:RengaSdk=$SdkPath" /v:minimal /nologo "/flp:logfile=$PSScriptRoot\build.log;verbosity=normal"
if ($LASTEXITCODE -ne 0) { throw 'Build failed; see build.log' }
Write-Host "BUILD OK: $PSScriptRoot\_build\$Configuration\RengaAccessControl" -ForegroundColor Green
