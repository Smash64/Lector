[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$PublishDirectory,
    [Parameter(Mandatory)]
    [string]$ZipPath,
    [ValidateSet('Fastest', 'Optimal', 'SmallestSize')]
    [string]$CompressionLevel
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$availableLevels = [Enum]::GetNames([IO.Compression.CompressionLevel])
if (-not $CompressionLevel) {
    $CompressionLevel = if ('SmallestSize' -in $availableLevels) { 'SmallestSize' } else { 'Optimal' }
}
if ($CompressionLevel -notin $availableLevels) {
    throw "Compression level '$CompressionLevel' is unavailable in this PowerShell runtime. Use Optimal or Fastest."
}
$level = [Enum]::Parse([IO.Compression.CompressionLevel], $CompressionLevel, $true)

$source = (Get-Item -LiteralPath $PublishDirectory).FullName.TrimEnd('\') + '\'
if (-not (Test-Path -LiteralPath (Join-Path $source 'LECTOR.exe') -PathType Leaf)) {
    throw 'The publish directory must contain LECTOR.exe.'
}
$zip = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ZipPath)
$zip = [IO.Path]::GetFullPath($zip)
if ([IO.Path]::GetExtension($zip) -ne '.zip') {
    throw 'Choose a destination ending in .zip.'
}
if ($zip.StartsWith($source, 'OrdinalIgnoreCase')) {
    throw 'Choose an archive path outside the publish directory.'
}
$checksum = "$zip.sha256"
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $checksum)) {
    throw 'The ZIP or checksum already exists. Choose a new archive path.'
}

$parent = [IO.Path]::GetDirectoryName($zip)
[void][IO.Directory]::CreateDirectory($parent)
$temporaryZip = Join-Path $parent ('.lector-zip-' + [guid]::NewGuid().ToString('N'))
$temporaryChecksum = "$temporaryZip.sha256"
$files = @(Get-ChildItem -LiteralPath $source -File -Recurse -Force)
$sourceBytes = ($files | Measure-Object -Property Length -Sum).Sum

try {
    [IO.Compression.ZipFile]::CreateFromDirectory($source, $temporaryZip, $level, $false)
    $archive = [IO.Compression.ZipFile]::OpenRead($temporaryZip)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $entries = [Collections.Generic.Dictionary[string, IO.Compression.ZipArchiveEntry]]::new([StringComparer]::Ordinal)
        foreach ($entry in $archive.Entries) {
            if ($entry.Name) {
                $entries.Add($entry.FullName.Replace('\', '/'), $entry)
            }
        }
        if ($entries.Count -ne $files.Count) {
            throw 'The ZIP file count differs from the publish directory.'
        }

        foreach ($file in $files) {
            $path = $file.FullName.Substring($source.Length).Replace('\', '/')
            if (-not $entries.ContainsKey($path) -or $entries[$path].Length -ne $file.Length) {
                throw "The ZIP is missing the expected file or length for '$path'."
            }

            $diskStream = [IO.File]::OpenRead($file.FullName)
            try {
                $diskHash = [Convert]::ToBase64String($sha.ComputeHash($diskStream))
            }
            finally {
                $diskStream.Dispose()
            }
            $archivedStream = $entries[$path].Open()
            try {
                $archivedHash = [Convert]::ToBase64String($sha.ComputeHash($archivedStream))
            }
            finally {
                $archivedStream.Dispose()
            }
            if ($diskHash -cne $archivedHash) {
                throw "The ZIP content differs from the published file '$path'."
            }
        }
    }
    finally {
        $sha.Dispose()
        $archive.Dispose()
    }

    $hash = (Get-FileHash -LiteralPath $temporaryZip -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLine = '{0}  {1}' -f $hash, [IO.Path]::GetFileName($zip)
    [IO.File]::WriteAllText($temporaryChecksum, $checksumLine + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporaryZip, $zip)
    try {
        [IO.File]::Move($temporaryChecksum, $checksum)
    }
    catch {
        [IO.File]::Delete($zip)
        throw
    }

    [pscustomobject]@{
        PublishDirectory = $source.TrimEnd('\')
        FileCount = $files.Count
        PublishedBytes = [long]$sourceBytes
        ZipPath = $zip
        ZipBytes = (Get-Item -LiteralPath $zip).Length
        CompressionLevel = $CompressionLevel
        SHA256 = $hash
        ChecksumPath = $checksum
    }
}
finally {
    [IO.File]::Delete($temporaryZip)
    [IO.File]::Delete($temporaryChecksum)
}
