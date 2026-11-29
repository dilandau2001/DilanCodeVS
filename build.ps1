# Compila la extensión. El VSIX queda en src\ClaudeCodeVS\bin\<config>\net472.
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "No se encontró MSBuild de Visual Studio." }
& $msbuild "$PSScriptRoot\src\ClaudeCodeVS.Voice\ClaudeCodeVS.Voice.csproj" /restore /p:Configuration=$Configuration /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $msbuild "$PSScriptRoot\src\ClaudeCodeVS\ClaudeCodeVS.csproj" /restore /p:Configuration=$Configuration /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-ChildItem "$PSScriptRoot\src\ClaudeCodeVS\bin\$Configuration" -Recurse -Filter *.vsix | Select-Object -ExpandProperty FullName
