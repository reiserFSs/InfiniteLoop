param([Parameter(ValueFromRemainingArguments = $true)][string[]] $GradleArguments)
$ErrorActionPreference = 'Stop'

$version = '8.10.2'
$expectedHash = '31c55713e40233a8303827ceb42ca48a47267a0ad4bab9177123121e71524c26'

# The distribution is downloaded and checked once, then kept: a verified copy is only ever moved into the cache whole, so a
# folder that exists there is complete.
$cacheRoot = if ($env:CRADLE_GRADLE_CACHE) { $env:CRADLE_GRADLE_CACHE } else { Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'cradle-gradle' }
$installed = Join-Path $cacheRoot "gradle-$version"
$script = if ($IsLinux -or $IsMacOS) { 'gradle' } else { 'gradle.bat' }
$executable = Join-Path $installed "bin/$script"

if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('cradle-gradle-' + [guid]::NewGuid())
    try {
        $null = New-Item -ItemType Directory -Path $temporary
        $archive = Join-Path $temporary "gradle-$version-bin.zip"
        $destination = Join-Path $temporary 'distribution'
        Invoke-WebRequest -Uri "https://services.gradle.org/distributions/gradle-$version-bin.zip" -OutFile $archive
        $actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) { throw "Gradle $version distribution checksum mismatch." }
        Expand-Archive -LiteralPath $archive -DestinationPath $destination
        if ($IsLinux -or $IsMacOS) { & chmod +x (Join-Path $destination "gradle-$version/bin/gradle") }
        $null = New-Item -ItemType Directory -Force -Path $cacheRoot
        if (Test-Path -LiteralPath $installed) { Remove-Item -LiteralPath $installed -Recurse -Force }
        Move-Item -LiteralPath (Join-Path $destination "gradle-$version") -Destination $installed
    } finally {
        Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
    }
}

& $executable @GradleArguments
if ($LASTEXITCODE -ne 0) { throw "Gradle exited with $LASTEXITCODE" }
