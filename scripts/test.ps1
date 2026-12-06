[CmdletBinding()]
param([string]$DotnetPath)

$ErrorActionPreference = 'Stop'
$dotnet = & (Join-Path $PSScriptRoot 'resolve-dotnet.ps1') $DotnetPath
$solution = Join-Path $PSScriptRoot '..\LECTOR.sln'
& $dotnet restore $solution
if ($LASTEXITCODE -ne 0) { throw "Restore failed ($LASTEXITCODE)." }
& $dotnet build $solution -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }
& $dotnet test $solution -c Release --no-build --no-restore
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
