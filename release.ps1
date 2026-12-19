<#
.SYNOPSIS
  Builds the files for a GitHub release into release\ (does not upload anything).
.DESCRIPTION
  NetPilot-<version>-Setup.exe            installer, .NET included
  NetPilot-<version>-Portable.zip         no installation, .NET included
  NetPilot-<version>-Portable-Small.zip   no installation, needs the .NET 8 Desktop Runtime
  SHA256SUMS.txt
  The version comes from src\NetPilot\NetPilot.csproj.
#>
$ErrorActionPreference = 'Stop'
$version = ([xml](Get-Content (Join-Path $PSScriptRoot 'src\NetPilot\NetPilot.csproj'))).Project.PropertyGroup.Version | Select-Object -First 1
$out = Join-Path $PSScriptRoot 'release'
$dist = Join-Path $PSScriptRoot 'dist'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null

function New-PortableZip([string]$Name) {
    $stage = Join-Path $out 'stage\NetPilot'
    New-Item -ItemType Directory $stage -Force | Out-Null
    Copy-Item (Join-Path $dist 'NetPilot.exe') $stage
    Copy-Item (Join-Path $PSScriptRoot 'README.md') $stage
    Set-Content (Join-Path $stage 'portable.txt') -Encoding ascii -Value 'While this file is here, NetPilot keeps its settings and logs in the "data" folder next to NetPilot.exe.'
    Compress-Archive $stage (Join-Path $out "$Name.zip")
    Remove-Item (Join-Path $out 'stage') -Recurse -Force
}

# Runs the tests once; the default (small) build comes last so dist\ ends up as build.ps1 leaves it.
& (Join-Path $PSScriptRoot 'build.ps1') -SelfContained
Copy-Item (Join-Path $dist 'NetPilot.exe') (Join-Path $out "NetPilot-$version-Setup.exe")
New-PortableZip "NetPilot-$version-Portable"
& (Join-Path $PSScriptRoot 'build.ps1') -SkipTests
New-PortableZip "NetPilot-$version-Portable-Small"

Get-ChildItem $out -File | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName).Hash.ToLower(), $_.Name } |
    Set-Content (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Get-ChildItem $out | ForEach-Object { '{0,-40} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB) }
