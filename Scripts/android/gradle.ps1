param([Parameter(ValueFromRemainingArguments = $true)][string[]] $GradleArguments)
$ErrorActionPreference = 'Stop'

$version = '8.10.2'
$expectedHash = '31c55713e40233a8303827ceb42ca48a47267a0ad4bab9177123121e71524c26'
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('cradle-gradle-' + [guid]::NewGuid())
$archive = Join-Path $temporary "gradle-$version-bin.zip"
$destination = Join-Path $temporary 'distribution'
$executable = Join-Path $destination "gradle-$version\bin\gradle.bat"

try {
    $null = New-Item -ItemType Directory -Path $temporary
    Invoke-WebRequest -Uri "https://services.gradle.org/distributions/gradle-$version-bin.zip" -OutFile $archive
    $actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash) { throw "Gradle $version distribution checksum mismatch." }
    Expand-Archive -LiteralPath $archive -DestinationPath $destination
    & $executable @GradleArguments
    if ($LASTEXITCODE -ne 0) { throw "Gradle exited with $LASTEXITCODE" }
} finally {
    Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
}
