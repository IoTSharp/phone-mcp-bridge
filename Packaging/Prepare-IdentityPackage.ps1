[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\..\output\private\phone-mcp\identity-package'),
    [string]$ExternalLocation = (Join-Path $PSScriptRoot '..\bin\Debug\net10.0-windows10.0.22621.0'),
    [string]$MakeAppxPath,
    [switch]$CreateUnsignedPackage
)

$ErrorActionPreference = 'Stop'
$utf8Encoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8Encoding
$OutputEncoding = $utf8Encoding

$packageDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
$externalDirectory = [System.IO.Path]::GetFullPath($ExternalLocation)
$assetsDirectory = Join-Path $packageDirectory 'Assets'
$executablePath = Join-Path $externalDirectory 'DarkHoney.PhoneMcpBridge.exe'
if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw 'Build the bridge for Windows 22621 before preparing its identity package.'
}
[System.IO.Directory]::CreateDirectory($assetsDirectory) | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.xml') -Destination (Join-Path $packageDirectory 'AppxManifest.xml') -Force

# Simple locally generated icons: no downloaded assets or credentials.
Add-Type -AssemblyName System.Drawing
foreach ($icon in @(
    @{ Name = 'StoreLogo.png'; Size = 50 },
    @{ Name = 'Square44x44Logo.png'; Size = 44 },
    @{ Name = 'Square150x150Logo.png'; Size = 150 }
)) {
    $bitmap = [System.Drawing.Bitmap]::new([int]$icon.Size, [int]$icon.Size)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $pen = [System.Drawing.Pen]::new([System.Drawing.Color]::White, [single]($icon.Size / 14))
    try {
        $graphics.Clear([System.Drawing.Color]::FromArgb(38, 62, 92))
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.DrawRectangle($pen, [single]($icon.Size * 0.31), [single]($icon.Size * 0.17), [single]($icon.Size * 0.38), [single]($icon.Size * 0.66))
        $bitmap.Save((Join-Path $assetsDirectory $icon.Name), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $pen.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

$unsignedPackage = $null
if ($CreateUnsignedPackage) {
    if ([string]::IsNullOrWhiteSpace($MakeAppxPath)) {
        $candidates = Get-ChildItem -LiteralPath 'C:\Program Files (x86)\Windows Kits\10\bin' -Directory |
            Where-Object { $_.Name -match '^10\.0\.\d+\.0$' } |
            Sort-Object { [version]$_.Name } -Descending
        $MakeAppxPath = $candidates | ForEach-Object { Join-Path $_.FullName 'x64\makeappx.exe' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if ([string]::IsNullOrWhiteSpace($MakeAppxPath)) {
        throw 'Windows SDK MakeAppx.exe was not found.'
    }
    $unsignedPackage = Join-Path ([System.IO.Path]::GetDirectoryName($packageDirectory)) 'PhoneMcpBridge.Identity.unsigned.msix'
    & $MakeAppxPath pack /d $packageDirectory /p $unsignedPackage /nv /o
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx failed: $LASTEXITCODE" }
}

# Deliberately prepare only. This helper does not install a package, create a
# certificate, register a transport, or dial. The host performs registration.
[pscustomobject]@{
    ManifestPath = Join-Path $packageDirectory 'AppxManifest.xml'
    ExternalLocation = $externalDirectory
    PackageName = 'DarkHoney.PhoneMcpBridge.Local'
    ApplicationId = 'PhoneMcpBridge'
    UnsignedPackage = $unsignedPackage
}
