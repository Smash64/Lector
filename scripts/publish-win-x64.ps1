[CmdletBinding()]
param(
    [string]$DotnetPath,
    [string]$OutputDirectory,
    [switch]$Optimize,
    [ValidateNotNullOrEmpty()]
    [ValidatePattern('^[a-zA-Z]{2,8}(?:-[a-zA-Z0-9]{1,8})*$')]
    [string[]]$ResourceLanguages = @('en', 'en-US', 'fr', 'zh-Hans', 'zh-Hant'),
    [switch]$KeepAllResourceLanguages,
    [switch]$IncludeSymbols,
    [switch]$NoRestore,
    [switch]$DisableBuildServers,
    [switch]$Zip,
    [string]$ZipPath,
    [ValidateSet('Fastest', 'Optimal', 'SmallestSize')]
    [string]$CompressionLevel
)

$ErrorActionPreference = 'Stop'
$dotnet = & (Join-Path $PSScriptRoot 'resolve-dotnet.ps1') $DotnetPath
$project = Join-Path $PSScriptRoot '..\src\LECTOR.App\LECTOR.App.csproj'
if (-not $OutputDirectory) {
    $folder = if ($Optimize) { 'win-x64-optimized' } else { 'win-x64' }
    $OutputDirectory = Join-Path $PSScriptRoot "..\artifacts\publish\$folder"
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$output = [IO.Path]::GetFullPath($output)
if ($output.Length -le [IO.Path]::GetPathRoot($output).Length) {
    throw 'Choose an output directory below the drive or share root.'
}
$output = $output.TrimEnd('\')
$publishTarget = $output
$publishOptions = @()
if ($Optimize) { $publishOptions += '-p:LectorOptimizePublish=true' }
if ($NoRestore) {
    $publishOptions += '--no-restore'
}
if ($DisableBuildServers) {
    $publishOptions += @('--disable-build-servers', '-m:1')
}

if ($Optimize) {
    if ((Test-Path -LiteralPath $output) -and
        (Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1)) {
        throw 'Use a new or empty output directory for the optimized release so previous files do not ship.'
    }

    $parent = [IO.Directory]::GetParent($output).FullName
    [void][IO.Directory]::CreateDirectory($parent)
    $publishTarget = [IO.Path]::GetFullPath((Join-Path $parent ('.lector-publish-' + [guid]::NewGuid().ToString('N'))))
    if (-not [IO.Directory]::GetParent($publishTarget).FullName.Equals($parent, 'OrdinalIgnoreCase')) {
        throw 'The publish staging path must be under the selected output parent.'
    }
}

$previousResourceLanguages = $env:SatelliteResourceLanguages
try {
    if ($Optimize) {
        # MSBuild reads process environment properties without native command-line list escaping.
        $env:SatelliteResourceLanguages = if ($KeepAllResourceLanguages) { $null } else { $ResourceLanguages -join ';' }
    }
    & $dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishTarget @publishOptions
    if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
    if (-not (Test-Path -LiteralPath (Join-Path $publishTarget 'LECTOR.exe') -PathType Leaf)) {
        throw 'The Windows publish did not produce LECTOR.exe.'
    }

    if ($Optimize) {
        if (-not $IncludeSymbols) {
            foreach ($symbol in @('LECTOR.pdb', 'LECTOR.Core.pdb', 'LECTOR.Infrastructure.pdb')) {
                [IO.File]::Delete((Join-Path $publishTarget $symbol))
            }
        }
        if (Test-Path -LiteralPath $output -PathType Container) {
            [IO.Directory]::Delete($output)
        }
        [IO.Directory]::Move($publishTarget, $output)
    }
}
finally {
    if ($Optimize) {
        $env:SatelliteResourceLanguages = $previousResourceLanguages
        if (Test-Path -LiteralPath $publishTarget -PathType Container) {
            Remove-Item -LiteralPath $publishTarget -Recurse -Force
        }
    }
}

Get-Item -LiteralPath (Join-Path $output 'LECTOR.exe')
if ($Zip -or $ZipPath) {
    if (-not $ZipPath) { $ZipPath = "$output.zip" }
    $zipOptions = @{ PublishDirectory = $output; ZipPath = $ZipPath }
    if ($CompressionLevel) { $zipOptions.CompressionLevel = $CompressionLevel }
    & (Join-Path $PSScriptRoot 'compress-win-x64.ps1') @zipOptions
}
