# Builds and packs a release. The release workflow builds the slow pieces on other machines at the same time and passes them
# in: -Apk is the signed app (pack-apk.ps1), -ServerBuild a folder with the server archive, its parts/ and their manifest
# (pack-server.ps1). Without them they are built here.
param([Parameter(Mandatory)][string] $OutputDirectory, [string] $Apk, [string] $ServerBuild)
$ErrorActionPreference = 'Stop'

function Invoke-Checked([string] $Tool, [string[]] $Arguments) {
    & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool exited with $LASTEXITCODE" }
}

function Copy-Runtime([string] $Source, [string] $Destination) {
    $sourcePath = (Resolve-Path -LiteralPath $Source).Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
    foreach ($file in Get-ChildItem -LiteralPath $sourcePath -Recurse -Force -File) {
        $relative = $file.FullName.Substring($sourcePath.Length + 1)
        if ($relative -match '(^|[\\/])__pycache__([\\/]|$)' -or $file.Extension -in '.pyc', '.pyo') { continue }
        $target = Join-Path $Destination $relative
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent)
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}

# The same files again as two smaller archives (update-runtime.sh): the runtime half (system packages and Python wheels)
# only changes when the dependencies do, so the app keeps it and downloads it again only when its id changes. The id
# covers the content of those files, not the archive, which differs on every build.
function New-SplitArchives([string] $Package, [string] $Directory) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    function New-ZipFromFiles([string] $Path, [object[]] $Files) {
        $archive = [IO.Compression.ZipFile]::Open($Path, 'Create')
        try {
            foreach ($file in $Files) {
                # Payloads that are already compressed are stored: no work to undo them on the phone.
                $level = if ($file.Name -match '\.(gz|deb|whl|apk)$') { 'NoCompression' } else { 'Optimal' }
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.Full, $file.Name, $level)
            }
        } finally {
            $archive.Dispose()
        }
    }
    $runtimeParts = @('runtime/debs', 'runtime/termux', 'runtime/wheels', 'runtime/requirements.lock')
    # The app itself stays out: the phone already has it (setup.sh and update-runtime.sh never use it), and it is published
    # on its own and in Infinite-Loop-Android.zip.
    $entries = @(Get-ChildItem -LiteralPath $Package -File -Recurse -Force | Where-Object { $_.Name -ne 'SHA256SUMS' } | ForEach-Object {
        [pscustomobject]@{ Full = $_.FullName; Name = $_.FullName.Substring($Package.Length + 1).Replace('\', '/') }
    } | Where-Object { $_.Name -ne 'Infinite-Loop.apk' })
    $runtimeEntries = @($entries | Where-Object { $entry = $_; @($runtimeParts | Where-Object { $entry.Name -eq $_ -or $entry.Name.StartsWith("$_/") }).Count -gt 0 })
    $serverEntries = @($entries | Where-Object { $runtimeEntries.Name -notcontains $_.Name })
    if ($runtimeEntries.Count -eq 0 -or $serverEntries.Count -eq 0) { throw 'Cannot split the release archive.' }
    $idLines = foreach ($entry in ($runtimeEntries | Sort-Object { $_.Name } -CaseSensitive)) {
        "$( (Get-FileHash -LiteralPath $entry.Full -Algorithm SHA256).Hash.ToLowerInvariant() )  $($entry.Name)"
    }
    $idBytes = [Text.UTF8Encoding]::new($false).GetBytes((($idLines -join "`n") + "`n"))
    $id = ([BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($idBytes)) -replace '-', '').ToLowerInvariant()
    $server = Join-Path $Directory 'Infinite-Loop-Server.zip'
    $setup = Join-Path $Directory 'Infinite-Loop-Setup.zip'
    $runtime = Join-Path $Directory 'Infinite-Loop-Runtime.zip'
    $idFile = Join-Path $Directory 'Infinite-Loop-Runtime.id'
    New-ZipFromFiles $server @($serverEntries | Sort-Object { $_.Name } -CaseSensitive)
    New-ZipFromFiles $setup @($serverEntries | Where-Object { $_.Name -ne 'server-arm64.tar.gz' } | Sort-Object { $_.Name } -CaseSensitive)
    New-ZipFromFiles $runtime @($runtimeEntries | Sort-Object { $_.Name } -CaseSensitive)
    [IO.File]::WriteAllText($idFile, $id + "`n", [Text.UTF8Encoding]::new($false))
    [pscustomobject]@{ Server = $server; Setup = $setup; Runtime = $runtime; IdFile = $idFile; Id = $id }
}

$root = Split-Path $PSScriptRoot -Parent
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$out = (Resolve-Path -LiteralPath $OutputDirectory).Path
if (@(Get-ChildItem -LiteralPath $out -Force).Count -ne 0) { throw 'Output directory must be empty.' }
$stage = (New-Item -ItemType Directory (Join-Path $out ('.infinite-loop-' + [guid]::NewGuid()))).FullName
$package = Join-Path $stage 'package'
$null = New-Item -ItemType Directory -Path $package

try {

# The app comes first: a missing signing key stops the run before the slow server build.
$packagedApk = Join-Path $package 'Infinite-Loop.apk'
if ($Apk) {
    Copy-Item -LiteralPath $Apk -Destination $packagedApk
    & (Join-Path $PSScriptRoot 'tools/verify-apk.ps1') -Apk $packagedApk
} else {
    & (Join-Path $PSScriptRoot 'pack-apk.ps1') -Apk $packagedApk
}

# The server archive is also published as parts (server_parts.py), listed in Infinite-Loop-Server.parts: an app that has
# the unchanged parts downloads only the others. They stay out of the package and its archives.
$serverParts = Join-Path $stage 'server-parts'
$serverPartsList = Join-Path $stage 'Infinite-Loop-Server.parts'
$serverArchive = Join-Path $package 'server-arm64.tar.gz'
if ($ServerBuild) {
    Copy-Item -LiteralPath (Join-Path $ServerBuild 'server-arm64.tar.gz') -Destination $serverArchive
    Copy-Item -LiteralPath (Join-Path $ServerBuild 'parts') -Destination $serverParts -Recurse
    Copy-Item -LiteralPath (Join-Path $ServerBuild 'Infinite-Loop-Server.parts') -Destination $serverPartsList
} else {
    & (Join-Path $PSScriptRoot 'pack-server.ps1') -Archive $serverArchive -PartsDirectory $serverParts -Manifest $serverPartsList
}

# The ARM64 workflow prepares and tests the complete offline dependency set before signing.
$python = if ($env:ASCNET_PYTHON) { $env:ASCNET_PYTHON } elseif (Get-Command python -ErrorAction SilentlyContinue) { 'python' } else { 'python3' }
$runtimeSource = Join-Path $PSScriptRoot 'runtime'
$dependencyLock = Join-Path $runtimeSource 'requirements.lock'
$debs = Join-Path $runtimeSource 'debs'
if (-not (Test-Path -LiteralPath $dependencyLock -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $debs 'MANIFEST.json') -PathType Leaf)) {
    throw 'Offline runtime dependencies are missing. Prepare the ARM64 runtime first (see .github/workflows/android-release.yml).'
}
Invoke-Checked $python @((Join-Path $PSScriptRoot 'wheelhouse.py'), 'verify', '--wheels', (Join-Path $runtimeSource 'wheels'),
    '--lock', $dependencyLock)
Invoke-Checked $python @((Join-Path $PSScriptRoot 'debbundle.py'), 'check', '--out', $debs)

$launcher = Join-Path $PSScriptRoot 'launcher'
$setup = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'setup.sh')).Replace("`r`n", "`n")
[IO.File]::WriteAllText((Join-Path $package 'setup.sh'), $setup, [Text.UTF8Encoding]::new($false))
$appConfig = Get-Content -LiteralPath (Join-Path $launcher 'app/build.gradle.kts') -Raw
if ($appConfig -notmatch '(?m)^\s*versionName = "((?:[A-Za-z]{1,16})?[0-9]{1,6}(?:\.[0-9]{1,6}){0,3}(?:-[0-9]{1,6}|-[A-Za-z]{1,16}(?:[.-]?[0-9]{1,6})?)?)"') { throw 'Cannot determine the Android runtime version.' }
[IO.File]::WriteAllText((Join-Path $package 'runtime-version.txt'), $Matches[1] + "`n", [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $package
Copy-Runtime (Join-Path $PSScriptRoot 'runtime') (Join-Path $package 'runtime')

# These four are not in the repository. The Android release workflow builds the first three on an ARM64 runner and puts them
# in Android/runtime before this script runs; the fourth comes from the pinned Shizuku release, checked by hash.
$packageRuntime = Join-Path $package 'runtime'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'outbound_proxy.py') -Destination $packageRuntime
$detector = Join-Path $packageRuntime 'moddetect-aarch64'
$wheel = Join-Path $packageRuntime 'wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl'
$onlinePlay = Join-Path $packageRuntime 'ascnet-p2p-aarch64'
foreach ($built in $detector, $wheel, $onlinePlay) {
    if (-not (Test-Path -LiteralPath $built -PathType Leaf)) { throw "Missing $(Split-Path $built -Leaf): build it first (see .github/workflows/android-release.yml)." }
}
$p2pLicenses = Join-Path $packageRuntime 'licenses/netwatch'
$null = New-Item -ItemType Directory -Force -Path $p2pLicenses
foreach ($name in 'LICENSE-APACHE', 'LICENSE-MIT') {
    if (-not (Test-Path -LiteralPath (Join-Path $p2pLicenses $name) -PathType Leaf)) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "../AscNet.P2P/vendor/netwatch/$name") -Destination $p2pLicenses
    }
}
$shizukuApk = 'shizuku-v13.6.0.r1086.2650830c-release.apk'
$shizukuSha256 = '6e273ab0e991c4e79bc8b1bbb9b9dd739ccac1a8712a541a214078886b7b790f'
$rishDexSha256 = '1953c1fd9708904f8fc1f67774843b4cc3d03e5f2a578ff4d654d0625456bc28'
$apkPath = Join-Path $stage $shizukuApk
Invoke-WebRequest -Uri "https://github.com/RikkaApps/Shizuku/releases/download/v13.6.0/$shizukuApk" -OutFile $apkPath
if ((Get-FileHash -LiteralPath $apkPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $shizukuSha256) { throw 'Shizuku release APK does not match its pinned hash.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$shizukuZip = [IO.Compression.ZipFile]::OpenRead($apkPath)
try {
    $dexPath = Join-Path $packageRuntime 'rish/rish_shizuku.dex'
    $null = New-Item -ItemType Directory -Force -Path (Split-Path $dexPath -Parent)
    [IO.Compression.ZipFileExtensions]::ExtractToFile($shizukuZip.GetEntry('assets/rish_shizuku.dex'), $dexPath, $true)
} finally {
    $shizukuZip.Dispose()
}
if ((Get-FileHash -LiteralPath $dexPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $rishDexSha256) { throw 'rish_shizuku.dex does not match its pinned hash.' }
# What was copied must still be complete: the lock is satisfiable from the bundled wheels alone and every bundled package is intact.
Invoke-Checked $python @((Join-Path $PSScriptRoot 'wheelhouse.py'), 'verify', '--wheels', (Join-Path $packageRuntime 'wheels'),
    '--lock', (Join-Path $packageRuntime 'requirements.lock'))
Invoke-Checked $python @((Join-Path $PSScriptRoot 'debbundle.py'), 'check', '--out', (Join-Path $packageRuntime 'debs'))
# Termux packages and the Ubuntu image (termuxbundle.py): optional, so a runtime built before them still packs.
$termuxBundle = Join-Path $packageRuntime 'termux'
if (Test-Path -LiteralPath (Join-Path $termuxBundle 'MANIFEST.json') -PathType Leaf) {
    Invoke-Checked $python @((Join-Path $PSScriptRoot 'termuxbundle.py'), 'check', '--out', $termuxBundle)
}
Copy-Item -LiteralPath (Join-Path $root 'Scripts/pgr_gm_bundle.py') -Destination $package
Copy-Item -LiteralPath (Join-Path $root 'Scripts/pgr_bundles.py') -Destination $package
Copy-Item -LiteralPath (Join-Path $root 'Scripts/pgr_prerelease.py') -Destination $package
$packageMods = Join-Path $package 'Mods'
[void][IO.Directory]::CreateDirectory($packageMods)
Get-ChildItem -LiteralPath (Join-Path $root 'Mods') -Force |
    Copy-Item -Destination $packageMods -Recurse

function Write-Manifest([string] $Directory, [string] $Path, [string[]] $Extra = @()) {
    $files = @(Get-ChildItem -LiteralPath $Directory -File -Recurse | Where-Object {
        $_.Name -ne 'SHA256SUMS' -and ($Directory -ne $out -or -not $_.FullName.StartsWith($stage + [IO.Path]::DirectorySeparatorChar))
    }) + @($Extra | ForEach-Object { Get-Item -LiteralPath $_ })
    $lines = foreach ($file in ($files | Sort-Object FullName)) {
        $name = if ($file.FullName.StartsWith($Directory + [IO.Path]::DirectorySeparatorChar)) { $file.FullName.Substring($Directory.Length + 1).Replace('\','/') } else { $file.Name }
        "$( (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant() )  $name"
    }
    [IO.File]::WriteAllLines($Path, [string[]]$lines, [Text.UTF8Encoding]::new($false))
}
Write-Manifest $package (Join-Path $package 'SHA256SUMS')
$zip = Join-Path $stage 'Infinite-Loop-Android.zip'
Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zip

$split = New-SplitArchives $package $stage
$serverZip = $split.Server
$setupZip = $split.Setup
$runtimeZip = $split.Runtime
$runtimeIdFile = $split.IdFile

foreach ($item in Get-ChildItem -LiteralPath $package) {
    if (Test-Path -LiteralPath (Join-Path $out $item.Name)) { throw "Output already exists: $($item.Name)" }
}
foreach ($name in 'Infinite-Loop-Android.zip', 'Infinite-Loop-Server.zip', 'Infinite-Loop-Setup.zip', 'Infinite-Loop-Runtime.zip', 'Infinite-Loop-Runtime.id', 'Infinite-Loop-Server.parts') {
    if (Test-Path -LiteralPath (Join-Path $out $name)) { throw "Output already exists: $name" }
}
Copy-Item -Path (Join-Path $package '*') -Destination $out -Recurse
Copy-Item -LiteralPath $zip, $serverZip, $setupZip, $runtimeZip, $runtimeIdFile, $serverPartsList -Destination $out
Copy-Item -Path (Join-Path $serverParts 'server-part-*.tar.gz') -Destination $out
Write-Manifest $out (Join-Path $out 'SHA256SUMS')
Write-Output "Release package: $(Join-Path $out 'Infinite-Loop-Android.zip')"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
