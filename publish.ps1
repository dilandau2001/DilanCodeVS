# Publishes the Release VSIX to the Visual Studio Marketplace.
# Needs the personal access token in $env:VS_MARKETPLACE_TOKEN (scope Marketplace > Manage). See PUBLISHING.md.
param([switch]$Build)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (-not $env:VS_MARKETPLACE_TOKEN) { throw 'Set $env:VS_MARKETPLACE_TOKEN first (see PUBLISHING.md).' }
if ($Build) { & .\build.ps1 }

$vsix = 'src\DilanCodeVS\bin\Release\net472\DilanCodeVS.vsix'
if (-not (Test-Path $vsix)) { throw "$vsix not found: run .\build.ps1 or pass -Build." }

# VsixPublisher.exe: from the Visual Studio SDK workload, or from the Microsoft.VSSDK.BuildTools NuGet package used by the build.
$publisher = Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.vssdk.buildtools\*\tools\vssdk\bin\VsixPublisher.exe" -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Directory.Parent.Parent.Parent.Name } -Descending | Select-Object -First 1
if (-not $publisher) {
    $publisher = Get-ChildItem "${env:ProgramFiles}\Microsoft Visual Studio\*\*\VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
}
if (-not $publisher) { throw 'VsixPublisher.exe not found: build once (restores Microsoft.VSSDK.BuildTools) or install the Visual Studio SDK workload.' }

$version = ([xml](Get-Content src\DilanCodeVS\source.extension.vsixmanifest)).PackageManifest.Metadata.Identity.Version
Write-Host "Publishing Dilan Code $version with $($publisher.FullName)"
& $publisher.FullName publish -payload $vsix -publishManifest marketplace\publishManifest.json -personalAccessToken $env:VS_MARKETPLACE_TOKEN
if ($LASTEXITCODE -ne 0) { throw "VsixPublisher failed ($LASTEXITCODE)." }
