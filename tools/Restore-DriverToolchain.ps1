[CmdletBinding()]
param(
    [string]$CachePath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$CachePath) { $CachePath = Join-Path $projectRoot 'output\private\phone-mcp\wdk-cache' }
$driverKitVersion = '10.0.28000.2526'
$nugetVersion = '6.14.0'
$nugetPath = Join-Path $CachePath 'nuget.exe'
New-Item -ItemType Directory -Path $CachePath -Force | Out-Null

if (!(Test-Path -LiteralPath $nugetPath)) {
    Invoke-WebRequest -Uri "https://dist.nuget.org/win-x86-commandline/v$nugetVersion/nuget.exe" -OutFile $nugetPath -TimeoutSec 120
}
$nugetSignature = Get-AuthenticodeSignature -LiteralPath $nugetPath
if ($nugetSignature.Status -ne 'Valid' -or $nugetSignature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    throw 'The downloaded NuGet executable has no valid Microsoft signature.'
}

$packagesPath = Join-Path $CachePath 'packages.config'
$packagesXml = @"
<?xml version="1.0" encoding="utf-8"?>
<packages>
  <package id="Microsoft.Windows.WDK.x64" version="$driverKitVersion" />
  <package id="Microsoft.Windows.SDK.CPP.x64" version="$driverKitVersion" />
  <package id="Microsoft.Windows.SDK.cpp" version="$driverKitVersion" />
</packages>
"@
[IO.File]::WriteAllText($packagesPath, $packagesXml, [Text.UTF8Encoding]::new($false))
& $nugetPath restore $packagesPath -PackagesDirectory $CachePath -Source 'https://api.nuget.org/v3/index.json' -NonInteractive -DirectDownload -Verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'The pinned Windows SDK/WDK restore failed.' }

[pscustomobject]@{
    version = $driverKitVersion
    cachePath = [IO.Path]::GetFullPath($CachePath)
    installedToSystem = $false
    driverLoaded = $false
}
