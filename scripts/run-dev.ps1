[CmdletBinding()]
param([string]$DotnetPath, [string]$DataDirectory)

$ErrorActionPreference = 'Stop'
$dotnet = & (Join-Path $PSScriptRoot 'resolve-dotnet.ps1') $DotnetPath
$project = Join-Path $PSScriptRoot '..\src\LECTOR.App\LECTOR.App.csproj'
$appArguments = @()
if ($DataDirectory) { $appArguments = @('--', '--data-dir', [IO.Path]::GetFullPath($DataDirectory)) }
& $dotnet run --project $project -c Release @appArguments
if ($LASTEXITCODE -ne 0) { throw "LECTOR did not exit successfully ($LASTEXITCODE)." }
