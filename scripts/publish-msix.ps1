[CmdletBinding()]
param(
    [string]$PublishDirectory,
    [string]$OutputDirectory,
    [string]$DotnetPath,
    [string]$WindowsSdkBin,
    [ValidatePattern('^(?:[0-9A-Fa-f]{40})?$')]
    [string]$CertificateThumbprint,
    [version]$PackageVersion = '1.0.0.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $root 'artifacts\publish\msix'
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$output = (New-Item -ItemType Directory -Path $output -Force).FullName

foreach ($part in @($PackageVersion.Major, $PackageVersion.Minor, $PackageVersion.Build, $PackageVersion.Revision)) {
    if ($part -lt 0 -or $part -gt 65535) {
        throw 'Use a four-part MSIX package version, with each part between 0 and 65535.'
    }
}
if ($PackageVersion.Major -eq 0) {
    throw 'The MSIX package major version must be greater than zero.'
}

if (-not $WindowsSdkBin) {
    $sdkProperties = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -ErrorAction SilentlyContinue
    $sdkRoot = $sdkProperties.KitsRoot10
    if ($sdkRoot) {
        $WindowsSdkBin = Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'bin') -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64' } |
            Where-Object { Test-Path -LiteralPath (Join-Path $_ 'makeappx.exe') -PathType Leaf } |
            Select-Object -First 1
    }
}
if (-not $WindowsSdkBin) {
    throw 'Install the Windows SDK or supply the SDK x64 executable directory with -WindowsSdkBin.'
}
$makeappx = Join-Path $WindowsSdkBin 'makeappx.exe'
if (-not (Test-Path -LiteralPath $makeappx -PathType Leaf)) {
    throw 'MakeAppx.exe was not found in the Windows SDK binary directory.'
}

$publisher = 'CN=LECTOR Development'
$suffix = '-unsigned'
if ($CertificateThumbprint) {
    $signTool = Join-Path $WindowsSdkBin 'signtool.exe'
    if (-not (Test-Path -LiteralPath $signTool -PathType Leaf)) {
        throw 'SignTool.exe was not found in the Windows SDK binary directory.'
    }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint"
    if (-not $certificate.HasPrivateKey) {
        throw 'The code-signing certificate needs its private key in Cert:\CurrentUser\My.'
    }
    $publisher = $certificate.Subject
    $suffix = ''
}

$packageName = "LECTOR-$PackageVersion-win-x64$suffix.msix"
$package = Join-Path $output $packageName
if (Test-Path -LiteralPath $package) {
    throw "The package already exists at $package. Choose a new version or output directory."
}

if ($PublishDirectory) {
    $publish = (Get-Item -LiteralPath $PublishDirectory).FullName
    $publishPrefix = $publish.TrimEnd('\') + '\'
    if ($output.Equals($publish, 'OrdinalIgnoreCase') -or $output.StartsWith($publishPrefix, 'OrdinalIgnoreCase')) {
        throw 'Choose an output directory outside the source publish directory.'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $publish 'LECTOR.exe') -PathType Leaf)) {
        throw 'The publish directory must contain LECTOR.exe from a Windows x64 publish.'
    }
}

$temp = [IO.Path]::GetFullPath((Join-Path $output ('.msix-stage-' + [guid]::NewGuid().ToString('N'))))
$tempParent = [IO.Directory]::GetParent($temp).FullName
if (-not $tempParent.Equals($output, 'OrdinalIgnoreCase')) {
    throw 'The MSIX staging directory must be under the requested output directory.'
}
$payload = Join-Path $temp 'payload'
$stagePackage = Join-Path $temp $packageName
[void][IO.Directory]::CreateDirectory($payload)
try {
    if ($PublishDirectory) {
        Get-ChildItem -LiteralPath $publish -Force |
            Copy-Item -Destination $payload -Recurse
    }
    else {
        $publishOptions = @{ OutputDirectory = $payload }
        if ($DotnetPath) {
            $publishOptions.DotnetPath = $DotnetPath
        }
        & (Join-Path $PSScriptRoot 'publish-win-x64.ps1') @publishOptions
    }

    $logos = Join-Path $payload 'PackageLogos'
    [void][IO.Directory]::CreateDirectory($logos)
    $iconPath = Join-Path $root 'src\LECTOR.App\Assets\LECTOR.ico'
    Add-Type -AssemblyName System.Drawing
    foreach ($size in @(44, 50, 150)) {
        $icon = [Drawing.Icon]::new($iconPath, $size, $size)
        try {
            $image = [Drawing.Bitmap]::new($size, $size)
            try {
                $graphics = [Drawing.Graphics]::FromImage($image)
                try {
                    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $source = $icon.ToBitmap()
                    try {
                        $graphics.DrawImage($source, 0, 0, $size, $size)
                    }
                    finally {
                        $source.Dispose()
                    }
                }
                finally {
                    $graphics.Dispose()
                }
                $image.Save((Join-Path $logos "Lector$size.png"), [Drawing.Imaging.ImageFormat]::Png)
            }
            finally {
                $image.Dispose()
            }
        }
        finally {
            $icon.Dispose()
        }
    }

    $escapedPublisher = [Security.SecurityElement]::Escape($publisher)
    $manifest = @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
         xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
         xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
         IgnorableNamespaces="uap uap10 rescap">
  <Identity Name="Lector.Desktop" Publisher="$escapedPublisher" Version="$PackageVersion" ProcessorArchitecture="x64" />
  <Properties>
    <DisplayName>LECTOR</DisplayName>
    <PublisherDisplayName>LECTOR</PublisherDisplayName>
    <Logo>PackageLogos\Lector50.png</Logo>
  </Properties>
  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" />
  </Dependencies>
  <Resources>
    <Resource Language="en-US" />
  </Resources>
  <Applications>
    <Application Id="Lector" Executable="LECTOR.exe" uap10:RuntimeBehavior="packagedClassicApp" uap10:TrustLevel="mediumIL">
      <uap:VisualElements DisplayName="LECTOR" Description="Local reading companion" BackgroundColor="transparent"
                          Square44x44Logo="PackageLogos\Lector44.png" Square150x150Logo="PackageLogos\Lector150.png" />
    </Application>
  </Applications>
  <Capabilities>
    <rescap:Capability Name="runFullTrust" />
  </Capabilities>
</Package>
"@
    Set-Content -LiteralPath (Join-Path $payload 'AppxManifest.xml') -Value $manifest -Encoding UTF8
    & $makeappx pack /d $payload /p $stagePackage
    if ($LASTEXITCODE -ne 0) {
        throw "MakeAppx failed with exit code $LASTEXITCODE."
    }
    if ($CertificateThumbprint) {
        & $signTool sign /fd SHA256 /sha1 $CertificateThumbprint $stagePackage
        if ($LASTEXITCODE -ne 0) {
            throw "SignTool failed with exit code $LASTEXITCODE."
        }
    }
    Move-Item -LiteralPath $stagePackage -Destination $package
    Write-Host "MSIX package: $package"
}
finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
