# Builds the extension. The VSIX ends up in src\DilanCodeVS\bin\<config>\net472.
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "No se encontró MSBuild de Visual Studio." }
& $msbuild "$PSScriptRoot\src\DilanCodeVS.Voice\DilanCodeVS.Voice.csproj" /restore /p:Configuration=$Configuration /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# The generated manifest is not always rebuilt incrementally: without this a new version can be packed with the old number.
Remove-Item "$PSScriptRoot\src\DilanCodeVS\obj\$Configuration\net472\extension.vsixmanifest", "$PSScriptRoot\src\DilanCodeVS\bin\$Configuration\net472\extension.vsixmanifest" -ErrorAction SilentlyContinue
& $msbuild "$PSScriptRoot\src\DilanCodeVS\DilanCodeVS.csproj" /restore /p:Configuration=$Configuration /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-ChildItem "$PSScriptRoot\src\DilanCodeVS\bin\$Configuration" -Recurse -Filter *.vsix | Select-Object -ExpandProperty FullName
