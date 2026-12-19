<#
.SYNOPSIS
  Builds NetPilot into a single file: dist\NetPilot.exe
.PARAMETER SelfContained
  Bundle the .NET runtime, so the target PC does not need the .NET 8 Desktop Runtime (much larger file).
.PARAMETER SkipTests
  Do not run the unit tests first.
#>
param([switch]$SelfContained, [switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
if (-not (Test-Path $dotnet)) { throw 'The .NET 8 SDK is missing. Install it with: winget install Microsoft.DotNet.SDK.8' }

$dist = Join-Path $PSScriptRoot 'dist'
if (-not $SkipTests) {
    & $dotnet test (Join-Path $PSScriptRoot 'NetPilot.sln') -c Release --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
}

$options = @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '--self-contained', "$($SelfContained.IsPresent)".ToLower())
if ($SelfContained) { $options += '-p:EnableCompressionInSingleFile=true' }
& $dotnet publish (Join-Path $PSScriptRoot 'src\NetPilot\NetPilot.csproj') -c Release -r win-x64 -o $dist --nologo @options
if ($LASTEXITCODE) { throw 'Build failed' }

$exe = Get-Item (Join-Path $dist 'NetPilot.exe')
'{0}  ({1:N1} MB)' -f $exe.FullName, ($exe.Length / 1MB)
