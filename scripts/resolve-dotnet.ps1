param([string]$DotnetPath)

if ($DotnetPath) {
    $resolved = Get-Command $DotnetPath -ErrorAction Stop
    return $resolved.Source
}

$localSdk = Join-Path $PSScriptRoot '..\.local\dotnet\dotnet.exe'
if (Test-Path -LiteralPath $localSdk -PathType Leaf) {
    return (Resolve-Path -LiteralPath $localSdk).Path
}

$command = Get-Command dotnet -ErrorAction SilentlyContinue
if ($command) { return $command.Source }
$systemSdk = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (Test-Path -LiteralPath $systemSdk -PathType Leaf) { return $systemSdk }
throw 'Install the .NET 10 SDK or pass -DotnetPath.'
