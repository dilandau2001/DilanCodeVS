# Close the Visual Studio started for the tests, install the latest build, restore the sample solution and open it
# again with the remote control (DILAN_REMOTE) and the request dump (DILAN_DUMP).
# Usage: powershell -File tools\remote-cycle.ps1 [-NoInstall] [-Work <folder with ShopSample>] [-Branch <branch>]
param([switch]$NoInstall, [string]$Branch = "feature/checkout-improvements", [string]$Work = "$env:TEMP\dilan-test")
$repo = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content "$repo\src\DilanCodeVS\source.extension.vsixmanifest" -Raw)).PackageManifest.Metadata.Identity.Version
$ide = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -property productPath
$installer = Join-Path (Split-Path $ide -Parent) "VSIXInstaller.exe"
$vsix = "$repo\dist\DilanCodeVS-$version.vsix"

$vs = Get-Process devenv -ErrorAction SilentlyContinue
if ($vs) {
  $vs | % { $_.CloseMainWindow() | Out-Null }
  for ($k = 0; $k -lt 30 -and (Get-Process devenv -ErrorAction SilentlyContinue); $k++) { Start-Sleep 1 }
  if (Get-Process devenv -ErrorAction SilentlyContinue) { Get-Process devenv | Stop-Process -Force; Start-Sleep 3; "VS forced to close" } else { "VS closed" }
}
if (-not $NoInstall) {
  New-Item -ItemType Directory -Force "$repo\dist" | Out-Null
  Copy-Item "$repo\src\DilanCodeVS\bin\Release\net472\DilanCodeVS.vsix" $vsix -Force
  $p = Start-Process $installer -ArgumentList "/quiet","/uninstall:DilanCode.VisualStudio" -Wait -PassThru; "uninstall $($p.ExitCode)"
  $p = Start-Process $installer -ArgumentList "/quiet","`"$vsix`"" -Wait -PassThru; "install $($p.ExitCode)"
}
git -C "$Work\ShopSample" checkout -q -f $Branch
git -C "$Work\ShopSample" reset -q --hard
git -C "$Work\ShopSample" clean -q -fd
"ShopSample reset: $(git -C "$Work\ShopSample" log --oneline -1)"
New-Item -ItemType Directory -Force "$Work\dump" | Out-Null
$env:DILAN_REMOTE = "1"
$env:DILAN_DUMP = "$Work\dump"
$p = Start-Process $ide -ArgumentList "`"$Work\ShopSample\ShopSample.slnx`"" -PassThru
"devenv $($p.Id)"
for ($k = 0; $k -lt 90; $k++) {
  Start-Sleep 2
  $lock = Get-ChildItem "$env:USERPROFILE\.claude\ide\*.lock" -ErrorAction SilentlyContinue | ? { (Get-Content $_ -Raw | ConvertFrom-Json).pid -eq $p.Id }
  if ($lock) { "ready: $($lock.Name)"; break }
}
