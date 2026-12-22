[CmdletBinding(DefaultParameterSetName = 'Patch')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Patch')]
    [switch]$Patch,

    [Parameter(Mandatory, ParameterSetName = 'Official')]
    [switch]$Official,

    [Parameter(Mandatory)]
    [string]$InputPath,

    [Parameter(ParameterSetName = 'Patch')]
    [string]$NativeLibrary,

    [Parameter(ParameterSetName = 'Patch')]
    [string]$ShieldLibrary,

    [Parameter(ParameterSetName = 'Patch')]
    [switch]$SdkOnly,

    [Parameter(Mandatory, ParameterSetName = 'Patch')]
    [string]$SigningKey,

    [Parameter(Mandatory, ParameterSetName = 'Patch')]
    [string]$SigningCertificate,

    [Parameter(Mandatory, ParameterSetName = 'Official')]
    [ValidatePattern('^[a-fA-F0-9]{64}$')]
    [string]$OfficialSigner,

    [Parameter(ParameterSetName = 'Patch')]
    [string]$OutputDirectory,

    [string]$Serial,

    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
$sdk = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT, (Join-Path $env:LOCALAPPDATA 'Android/Sdk')) |
    Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Container) } |
    Select-Object -First 1
if (-not $sdk) { throw 'Android SDK が見つかりません。' }
$buildTools = Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Directory |
    Where-Object { $_.Name -match '^[0-9]+[.][0-9]+[.][0-9]+$' } |
    Sort-Object { [version]$_.Name } -Descending |
    Where-Object {
        (Test-Path -LiteralPath (Join-Path $_.FullName 'aapt2.exe')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'lib/apksigner.jar'))
    } | Select-Object -First 1
if (-not $buildTools) { throw 'Android SDK Build Tools が見つかりません。' }

$aapt = Join-Path $buildTools.FullName 'aapt2.exe'
$apksigner = Join-Path $buildTools.FullName 'lib/apksigner.jar'
$java = (Get-Command java -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
$adbArguments = @()
if ($Serial) { $adbArguments = @('-s', $Serial) }

function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    $output = & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "コマンドが失敗しました ($LASTEXITCODE)。 $([IO.Path]::GetFileName($Program))" }
    return $output
}

function Get-ApkIdentity([IO.FileInfo]$Apk) {
    $manifest = @(Invoke-Checked $aapt @('dump', 'xmltree', '--file', 'AndroidManifest.xml', $Apk.FullName))
    $manifestElement = $manifest | Select-String '^( *)E: manifest\b' | Select-Object -First 1
    if (-not $manifestElement) { throw "APKのマニフェストを読めません。 $($Apk.Name)" }
    $attributePrefix = '^' + $manifestElement.Matches[0].Groups[1].Value + '  A: '
    $attributes = $manifest | Where-Object { $_ -match $attributePrefix }
    $packageLine = $attributes | Select-String ($attributePrefix + 'package="([^"]+)"') | Select-Object -First 1
    $splitLine = $attributes | Select-String ($attributePrefix + 'split="([^"]+)"') | Select-Object -First 1
    $versionLine = $attributes | Select-String 'android:versionCode[(][^)]*[)]=([0-9]+)\s*$' | Select-Object -First 1
    $versionMajorLine = $attributes | Select-String 'android:versionCodeMajor[(][^)]*[)]=([0-9]+)\s*$' | Select-Object -First 1
    if (-not $packageLine -or -not $versionLine) { throw "APKの識別情報を読めません。 $($Apk.Name)" }

    $signature = @(Invoke-Checked $java @('-jar', $apksigner, 'verify', '--min-sdk-version', '29', '--print-certs', $Apk.FullName))
    $digests = @($signature | Select-String '^Signer #[0-9]+ certificate SHA-256 digest: ([a-fA-F0-9]{64})$')
    if ($digests.Count -ne 1) { throw "署名者を1件に特定できません。 $($Apk.Name)" }

    $major = if ($versionMajorLine) { $versionMajorLine.Matches[0].Groups[1].Value } else { '0' }
    [pscustomobject]@{
        File = $Apk
        Package = $packageLine.Matches[0].Groups[1].Value
        Version = "$major.$($versionLine.Matches[0].Groups[1].Value)"
        Split = if ($splitLine) { $splitLine.Matches[0].Groups[1].Value } else { '' }
        Signer = $digests[0].Matches[0].Groups[1].Value
    }
}

function Get-ApkSet([IO.FileInfo[]]$Files) {
    if ($Files.Count -eq 0) { throw 'APKが見つかりません。' }
    $entries = @($Files | ForEach-Object { Get-ApkIdentity $_ })
    $base = @($entries | Where-Object { -not $_.Split })
    if ($base.Count -ne 1) { throw 'ベースAPKを1個含めてください。' }
    $id = $base[0]
    if ($id.Package -cnotmatch '^com[.](?:kurogame|herogame)[.](?:gplay[.])?(?:punishing[.]grayraven[.](?:en|jp|kr|tw)|haru[.](?:kuro|hero))$') {
        throw 'JP・EN・CN・KR・TWのゲームAPKを指定してください。'
    }
    $splits = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $entries) {
        if ($entry.Package -cne $id.Package -or $entry.Version -ne $id.Version -or $entry.Signer -ne $id.Signer -or
            -not $splits.Add($entry.Split)) {
            throw 'APKのパッケージ名、バージョン、署名、または分割構成が一致しません。'
        }
    }
    return [pscustomobject]@{ Identity = $id; Entries = $entries; Splits = $splits }
}

function New-WorkFolder([string]$Parent) {
    $path = Join-Path $Parent ('.cradle-apk-' + [guid]::NewGuid().ToString('N'))
    return (New-Item -ItemType Directory -Path $path).FullName
}

function Remove-WorkFolder([string]$Path) {
    if ($Path -and (Split-Path -Leaf $Path) -match '^[.]cradle-apk-[a-f0-9]{32}$' -and
        (Test-Path -LiteralPath $Path -PathType Container) -and (Resolve-Path -LiteralPath $Path).Path -eq $Path) {
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
}

$inputItem = Get-Item -LiteralPath $InputPath
$inputApks = if ($inputItem.PSIsContainer) {
    @(Get-ChildItem -LiteralPath $inputItem.FullName -File -Filter '*.apk' | Sort-Object Name)
} elseif ($inputItem.Extension -ieq '.apk') {
    @($inputItem)
} else { throw 'APKファイルまたは分割APKを含むフォルダーを指定してください。' }

$source = Get-ApkSet $inputApks
$targetSigner = if ($Official) {
    if ($source.Identity.Signer -ne $OfficialSigner) { throw '指定された公式証明書とAPKの署名が一致しません。' }
    $source.Identity.Signer
} else {
    if ([bool]$NativeLibrary -eq [bool]$SdkOnly) {
        throw 'ネイティブライブラリか -SdkOnly のどちらかを指定してください。'
    }
    $native = if ($SdkOnly) { '--sdk-only' } else { (Get-Item -LiteralPath $NativeLibrary).FullName }
    $shield = if ($SdkOnly) { $null } else {
        if ([string]::IsNullOrWhiteSpace($ShieldLibrary)) { throw 'ShieldLibrary is required for a native patch.' }
        (Get-Item -LiteralPath $ShieldLibrary).FullName
    }
    $key = (Get-Item -LiteralPath $SigningKey).FullName
    $certificate = (Get-Item -LiteralPath $SigningCertificate).FullName
    (Get-FileHash -LiteralPath $certificate -Algorithm SHA256).Hash
}

$stage = $null
$work = New-WorkFolder ([IO.Path]::GetTempPath())
try {
    if (-not $OutputDirectory) {
        $adb = Join-Path $sdk 'platform-tools/adb.exe'
        if (-not (Test-Path -LiteralPath $adb)) { $adb = (Get-Command adb -CommandType Application | Select-Object -First 1 -ExpandProperty Source) }
        $null = Invoke-Checked $adb ($adbArguments + @('get-state'))
        $packageRows = @(Invoke-Checked $adb ($adbArguments + @('shell', 'pm', 'list', 'packages', $source.Identity.Package)))
        if ("package:$($source.Identity.Package)" -cin $packageRows) {
            $paths = @(Invoke-Checked $adb ($adbArguments + @('shell', 'pm', 'path', $source.Identity.Package)))
            $installedBase = @($paths | Where-Object { $_ -cmatch '^package:/\S+/base[.]apk$' })
            if ($installedBase.Count -ne 1) { throw '実機のベースAPKを特定できません。' }
            $installedPath = Join-Path $work 'installed.apk'
            $null = Invoke-Checked $adb ($adbArguments + @('pull', $installedBase[0].Substring(8), $installedPath))
            $installed = Get-ApkIdentity (Get-Item -LiteralPath $installedPath)
            Remove-Item -LiteralPath $installedPath
            if ($installed.Package -cne $source.Identity.Package -or $installed.Signer -ne $targetSigner) {
                throw '実機と適用候補の署名が異なります。データを消さずにこのAPKへ上書きできません。'
            }
            if ([version]$source.Identity.Version -lt [version]$installed.Version) {
                throw '実機より古いAPKは上書きできません。'
            }
        }
    }

    if ($CheckOnly) {
        "$($source.Identity.Package) / ver. $($source.Identity.Version) / APK $($source.Entries.Count) 件の事前確認に合格しました。"
        return
    }

    $selected = $source
    if ($Patch) {
        $javac = (Get-Command javac -CommandType Application | Select-Object -First 1 -ExpandProperty Source)
        $classes = Join-Path $work 'classes'
        New-Item -ItemType Directory -Path $classes | Out-Null
        $javaSource = Join-Path $PSScriptRoot 'launcher/app/src/main/java/jp/cradle/link'
        $null = Invoke-Checked $javac @(
            '--release', '17', '-encoding', 'UTF-8', '-d', $classes,
            (Join-Path $javaSource 'RedTideSigner.java'), (Join-Path $javaSource 'RedTidePatcher.java'),
            (Join-Path $PSScriptRoot 'tools/LocalClientApk.java')
        )
        $resultPath = Join-Path $work 'patched'
        $patchInputs = if ($SdkOnly) { @($source.Identity.File.FullName) } else { @($inputApks.FullName) }
        $patchArguments = @('-cp', $classes, 'jp.cradle.link.LocalClientApk', $resultPath, $native, $key, $certificate)
        if ($shield) { $patchArguments += @('--shield', $shield) }
        $null = Invoke-Checked $java ($patchArguments + $patchInputs)
        if ($SdkOnly) {
            $signed = Join-Path $work 'signed'
            New-Item -ItemType Directory -Path $signed | Out-Null
            foreach ($entry in $source.Entries) {
                $sourceFile = if ($entry.Split) { $entry.File.FullName } else { Join-Path $resultPath $entry.File.Name }
                $output = Join-Path $signed $entry.File.Name
                $null = Invoke-Checked $java @(
                    '-jar', $apksigner, 'sign', '--min-sdk-version', '29',
                    '--v1-signing-enabled', 'false', '--v4-signing-enabled', 'false',
                    '--key', $key, '--cert', $certificate, '--out', $output, $sourceFile
                )
            }
            $resultPath = $signed
        }
        $selected = Get-ApkSet @(Get-ChildItem -LiteralPath $resultPath -File -Filter '*.apk')
        if ($selected.Identity.Package -cne $source.Identity.Package -or
            $selected.Identity.Version -ne $source.Identity.Version -or $selected.Identity.Signer -ne $targetSigner -or
            -not $source.Splits.SetEquals($selected.Splits)) {
            throw '再署名したAPKの識別情報が入力と一致しません。'
        }
    }

    if ($OutputDirectory) {
        if (Test-Path -LiteralPath $OutputDirectory) { throw '出力先は新しいフォルダーを指定してください。' }
        $parent = (Resolve-Path -LiteralPath (Split-Path -Parent ([IO.Path]::GetFullPath($OutputDirectory)))).Path
        $stage = New-WorkFolder $parent
        foreach ($entry in $selected.Entries) {
            Copy-Item -LiteralPath $entry.File.FullName -Destination $stage
        }
        Rename-Item -LiteralPath $stage -NewName (Split-Path -Leaf $OutputDirectory)
        $stage = $null
        "再署名したAPKを出力しました。 $([IO.Path]::GetFullPath($OutputDirectory))"
    } else {
        $apks = @($selected.Entries | ForEach-Object { $_.File.FullName })
        $command = if ($apks.Count -eq 1) { 'install' } else { 'install-multiple' }
        Invoke-Checked $adb ($adbArguments + @($command, '-r') + $apks)
    }
} finally {
    Remove-WorkFolder $stage
    Remove-WorkFolder $work
}
