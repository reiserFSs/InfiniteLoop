# Fails unless -Apk carries a valid signature.
param([Parameter(Mandatory)][string] $Apk)
$ErrorActionPreference = 'Stop'
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } elseif ($env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT } else { Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
$name = if ($IsLinux -or $IsMacOS) { 'apksigner' } else { 'apksigner.bat' }
$signer = Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Directory | Sort-Object { [version]($_.Name -replace '-.*$','') } -Descending | ForEach-Object { Join-Path $_.FullName $name } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $signer) { throw 'Android SDK apksigner not found.' }
& $signer verify --verbose --print-certs $Apk
if ($LASTEXITCODE -ne 0) { throw "$signer exited with $LASTEXITCODE" }
