param([Parameter(Mandatory)][string] $OutputDirectory)
$ErrorActionPreference = 'Stop'

$signingNames = @('ASCNET_KEYSTORE', 'ASCNET_KEYSTORE_PASSWORD', 'ASCNET_KEY_ALIAS', 'ASCNET_KEY_PASSWORD')
$missing = @($signingNames | Where-Object { [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($_)) })
if ($missing.Count -gt 0) { throw "Release signing configuration is missing: $($missing -join ', ')" }
if (-not (Test-Path -LiteralPath $env:ASCNET_KEYSTORE -PathType Leaf)) { throw 'Release signing configuration: keystore file not found.' }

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

$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$out = (Resolve-Path -LiteralPath $OutputDirectory).Path
if (@(Get-ChildItem -LiteralPath $out -Force).Count -ne 0) { throw 'Output directory must be empty.' }
$stage = (New-Item -ItemType Directory (Join-Path $out ('.infinite-loop-' + [guid]::NewGuid()))).FullName
$publish = Join-Path $stage 'server'
$package = Join-Path $stage 'package'
$null = New-Item -ItemType Directory -Path $publish, $package

try {

Invoke-Checked dotnet @('publish', (Join-Path $root 'AscNet/AscNet.csproj'), '-c', 'Release', '-r', 'linux-arm64',
    '--self-contained', 'false', '-o', $publish, '--nologo')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'relay.py') -Destination (Join-Path $publish 'relay.py')
if (Get-ChildItem -LiteralPath $publish -Recurse -Force -File | Where-Object {
    $_.Extension -in '.pcap','.pcapng','.wt','.bson','.log','.apk'
}) { throw "Unexpected runtime material in $publish" }
Invoke-Checked tar @('-czf', (Join-Path $package 'server-arm64.tar.gz'), '-C', $publish, '.')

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
Invoke-Checked (Join-Path $PSScriptRoot 'gradle.ps1') @('-p', $launcher, ':app:assembleRelease', '--console=plain', '--no-daemon')
Copy-Item -LiteralPath (Join-Path $launcher 'app/build/outputs/apk/release/app-release.apk') -Destination (Join-Path $package 'Infinite-Loop.apk')
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } elseif ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT } else { Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$signer = Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Directory | Sort-Object { [version]($_.Name -replace '-.*$','') } -Descending | ForEach-Object { Join-Path $_.FullName 'apksigner.bat' } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $signer) { throw 'Android SDK apksigner not found.' }
Invoke-Checked $signer @('verify', '--verbose', (Join-Path $package 'Infinite-Loop.apk'))
$setup = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'setup.sh')).Replace("`r`n", "`n")
[IO.File]::WriteAllText((Join-Path $package 'setup.sh'), $setup, [Text.UTF8Encoding]::new($false))
$appConfig = Get-Content -LiteralPath (Join-Path $launcher 'app/build.gradle.kts') -Raw
if ($appConfig -notmatch '(?m)^\s*versionName = "([0-9.]+)"') { throw 'Cannot determine the Android runtime version.' }
[IO.File]::WriteAllText((Join-Path $package 'runtime-version.txt'), $Matches[1] + "`n", [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $package
Copy-Runtime (Join-Path $PSScriptRoot 'runtime') (Join-Path $package 'runtime')

# These three are not in the repository. The Android release workflow builds the first two on an ARM64 runner and puts them
# in Scripts/android/runtime before this script runs; the third comes from the pinned Shizuku release, checked by hash.
$packageRuntime = Join-Path $package 'runtime'
$detector = Join-Path $packageRuntime 'moddetect-aarch64'
$wheel = Join-Path $packageRuntime 'wheels/unitypy-1.25.2-cp312-cp312-linux_aarch64.whl'
foreach ($built in $detector, $wheel) {
    if (-not (Test-Path -LiteralPath $built -PathType Leaf)) { throw "Missing $(Split-Path $built -Leaf): build it first (see .github/workflows/android-release.yml)." }
}
$shizukuApk = 'shizuku-v13.6.0.r1086.2650830c-release.apk'
$shizukuSha256 = '6e273ab0e991c4e79bc8b1bbb9b9dd739ccac1a8712a541a214078886b7b790f'
$rishDexSha256 = '1953c1fd9708904f8fc1f67774843b4cc3d03e5f2a578ff4d654d0625456bc28'
$apkPath = Join-Path $stage $shizukuApk
Invoke-WebRequest -Uri "https://github.com/RikkaApps/Shizuku/releases/download/v13.6.0/$shizukuApk" -OutFile $apkPath
if ((Get-FileHash -LiteralPath $apkPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $shizukuSha256) { throw 'Shizuku release APK does not match its pinned hash.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$apk = [IO.Compression.ZipFile]::OpenRead($apkPath)
try {
    $dexPath = Join-Path $packageRuntime 'rish/rish_shizuku.dex'
    $null = New-Item -ItemType Directory -Force -Path (Split-Path $dexPath -Parent)
    [IO.Compression.ZipFileExtensions]::ExtractToFile($apk.GetEntry('assets/rish_shizuku.dex'), $dexPath, $true)
} finally {
    $apk.Dispose()
}
if ((Get-FileHash -LiteralPath $dexPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $rishDexSha256) { throw 'rish_shizuku.dex does not match its pinned hash.' }
# What was copied must still be complete: the lock is satisfiable from the bundled wheels alone and every bundled package is intact.
Invoke-Checked $python @((Join-Path $PSScriptRoot 'wheelhouse.py'), 'verify', '--wheels', (Join-Path $packageRuntime 'wheels'),
    '--lock', (Join-Path $packageRuntime 'requirements.lock'))
Invoke-Checked $python @((Join-Path $PSScriptRoot 'debbundle.py'), 'check', '--out', (Join-Path $packageRuntime 'debs'))
Copy-Item -LiteralPath (Join-Path $root 'Scripts/pgr_gm_bundle.py') -Destination $package
Copy-Item -LiteralPath (Join-Path $root 'Scripts/pgr_bundles.py') -Destination $package
Copy-Item -LiteralPath (Join-Path $root 'Mods') -Destination (Join-Path $package 'Mods') -Recurse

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
foreach ($item in Get-ChildItem -LiteralPath $package) {
    if (Test-Path -LiteralPath (Join-Path $out $item.Name)) { throw "Output already exists: $($item.Name)" }
}
if (Test-Path -LiteralPath (Join-Path $out 'Infinite-Loop-Android.zip')) { throw 'Output already exists: Infinite-Loop-Android.zip' }
Copy-Item -Path (Join-Path $package '*') -Destination $out -Recurse
Copy-Item -LiteralPath $zip -Destination $out
Write-Manifest $out (Join-Path $out 'SHA256SUMS')
Write-Output "Release package: $(Join-Path $out 'Infinite-Loop-Android.zip')"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
