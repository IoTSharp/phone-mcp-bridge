[CmdletBinding()]
param(
    [string]$CachePath,
    [string]$OutputPath,
    [switch]$Restore,
    [switch]$ExperimentalScoChannel
)

$ErrorActionPreference = 'Stop'
$phoneProjectRoot = Split-Path -Parent $PSScriptRoot
$phoneRepositoryRoot = $phoneProjectRoot
if (!$CachePath) { $CachePath = Join-Path $phoneRepositoryRoot 'output\private\phone-mcp\wdk-cache' }
if (!$OutputPath) { $OutputPath = Join-Path $phoneRepositoryRoot 'output\private\phone-mcp\sco-driver-build' }
$CachePath = [IO.Path]::GetFullPath($CachePath)
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
if ($Restore) { & (Join-Path $PSScriptRoot 'Restore-DriverToolchain.ps1') -CachePath $CachePath }

$driverKitVersion = '10.0.28000.2526'
$windowsKitVersion = '10.0.28000.0'
$kmdfVersion = '1.31'
$wdkRoot = Join-Path $CachePath "Microsoft.Windows.WDK.x64.$driverKitVersion\c"
$sdkRoot = Join-Path $CachePath "Microsoft.Windows.SDK.CPP.$driverKitVersion\c"
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (!(Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio Installer vswhere.exe is required.' }
$vsRoot = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vsRoot) { throw 'The Visual C++ x64 compiler is required.' }
$msvcVersion = (Get-Content -LiteralPath (Join-Path $vsRoot 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt') -Raw).Trim()
$msvcRoot = Join-Path $vsRoot "VC\Tools\MSVC\$msvcVersion"
$cl = Join-Path $msvcRoot 'bin\Hostx64\x64\cl.exe'
$link = Join-Path $msvcRoot 'bin\Hostx64\x64\link.exe'
$dumpbin = Join-Path $msvcRoot 'bin\Hostx64\x64\dumpbin.exe'
$driverSourceRoot = Join-Path $phoneProjectRoot 'Driver'
$driverSources = @('DarkHoneyScoDriver.c', 'DarkHoneyScoBluetooth.c')
if ($ExperimentalScoChannel) { $driverSources += 'DarkHoneyScoChannel.c' }
$requiredPaths = @($cl, $link, (Join-Path $wdkRoot "Include\$windowsKitVersion\km\bthddi.h"), (Join-Path $wdkRoot "Include\wdf\kmdf\$kmdfVersion\wdf.h"))
foreach ($requiredPath in $requiredPaths) {
    if (!(Test-Path -LiteralPath $requiredPath)) { throw "Required driver build input missing: $requiredPath" }
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
$includePaths = @(
    (Join-Path $msvcRoot 'include'),
    (Join-Path $wdkRoot "Include\$windowsKitVersion\km"),
    (Join-Path $sdkRoot "Include\$windowsKitVersion\shared"),
    (Join-Path $sdkRoot "Include\$windowsKitVersion\ucrt"),
    (Join-Path $wdkRoot "Include\wdf\kmdf\$kmdfVersion")
)
$compileOptions = @('/nologo','/c','/TC','/kernel','/GS','/guard:cf','/W4','/WX','/external:W0','/Zp8','/Zl','/Zi','/O2',
    '/D_AMD64_','/D_WIN64','/D_WIN32_WINNT=0x0A00','/DNTDDI_VERSION=0x0A000008','/DPOOL_NX_OPTIN=1',
    "/Fd$(Join-Path $OutputPath 'DarkHoneySco.compile.pdb')")
if ($ExperimentalScoChannel) {
    $compileOptions += '/DDHSCO_EXPERIMENTAL_CHANNEL=1'
    Write-Warning 'Experimental channel qualification only. No PCM support.'
}
foreach ($includePath in $includePaths) { $compileOptions += "/external:I$includePath" }
$compileOptions += "/I$driverSourceRoot"
$objects = @()
foreach ($sourceName in $driverSources) {
    $sourcePath = Join-Path $driverSourceRoot $sourceName
    $objectPath = Join-Path $OutputPath ([IO.Path]::GetFileNameWithoutExtension($sourceName) + '.obj')
    & $cl @compileOptions "/Fo$objectPath" $sourcePath
    if ($LASTEXITCODE -ne 0) { throw "Kernel compilation failed: $sourceName" }
    $objects += $objectPath
}
$kernelLib = Join-Path $wdkRoot "Lib\$windowsKitVersion\km\x64"
$kmdfLib = Join-Path $wdkRoot "Lib\wdf\kmdf\x64\$kmdfVersion"
$driverImage = Join-Path $OutputPath 'DarkHoneySco.sys'
$linkOptions = @('/nologo','/DRIVER','/SUBSYSTEM:NATIVE,10.00','/ENTRY:FxDriverEntry','/NODEFAULTLIB',
    '/MACHINE:X64','/INTEGRITYCHECK','/DYNAMICBASE','/NXCOMPAT','/GUARD:CF','/RELEASE','/DEBUG:FULL','/OPT:REF','/OPT:ICF','/Brepro',
    "/OUT:$driverImage", "/PDB:$(Join-Path $OutputPath 'DarkHoneySco.pdb')", "/LIBPATH:$kernelLib", "/LIBPATH:$kmdfLib",
    'ntoskrnl.lib','hal.lib','wmilib.lib','BufferOverflowFastFailK.lib','WdfLdr.lib','WdfDriverEntry.lib')
& $link @linkOptions @objects
if ($LASTEXITCODE -ne 0) { throw 'Kernel driver linking failed.' }

$infPath = Join-Path $OutputPath 'DarkHoneySco.inf'
Copy-Item -LiteralPath (Join-Path $driverSourceRoot 'DarkHoneySco.inf') -Destination $infPath -Force
$infVerifier = Join-Path $wdkRoot "tools\$windowsKitVersion\x64\infverif.exe"
& $infVerifier /w $infPath
if ($LASTEXITCODE -ne 0) { throw 'Driver INF verification failed.' }
$headersPath = Join-Path $OutputPath 'pe-headers.txt'
& $dumpbin /headers /imports $driverImage | Set-Content -LiteralPath $headersPath -Encoding utf8
if ($LASTEXITCODE -ne 0) { throw 'Driver PE inspection failed.' }
$driverBuildResult = [ordered]@{
    builtAt = [DateTimeOffset]::Now.ToString('o')
    driver = $driverImage
    sha256 = (Get-FileHash -LiteralPath $driverImage -Algorithm SHA256).Hash
    kitVersion = $driverKitVersion
    msvcVersion = $msvcVersion
    kmdfVersion = $kmdfVersion
    infVerified = $true
    signed = $false
    installed = $false
    loaded = $false
    experimentalScoChannel = [bool]$ExperimentalScoChannel
    audioCaptureVerified = $false
    audioPlaybackVerified = $false
}
[IO.File]::WriteAllText((Join-Path $OutputPath 'build-result.json'), ($driverBuildResult | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
[pscustomobject]$driverBuildResult
