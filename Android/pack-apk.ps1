# Builds the signed app and copies it to -Apk. The signing key comes from the ASCNET_KEY* variables.
param([Parameter(Mandatory)][string] $Apk)
$ErrorActionPreference = 'Stop'
$signingNames = @('ASCNET_KEYSTORE', 'ASCNET_KEYSTORE_PASSWORD', 'ASCNET_KEY_ALIAS', 'ASCNET_KEY_PASSWORD')
$missing = @($signingNames | Where-Object { [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($_)) })
if ($missing.Count -gt 0) { throw "Release signing configuration is missing: $($missing -join ', ')" }
if (-not (Test-Path -LiteralPath $env:ASCNET_KEYSTORE -PathType Leaf)) { throw 'Release signing configuration: keystore file not found.' }
$launcher = Join-Path $PSScriptRoot 'launcher'
$arguments = @('-p', $launcher, ':app:assembleRelease', '--console=plain', '--no-daemon')
& (Join-Path $PSScriptRoot 'gradle.ps1') @arguments
$null = New-Item -ItemType Directory -Force -Path (Split-Path ([IO.Path]::GetFullPath($Apk, $PWD.Path)) -Parent)
Copy-Item -LiteralPath (Join-Path $launcher 'app/build/outputs/apk/release/app-release.apk') -Destination $Apk
& (Join-Path $PSScriptRoot 'tools/verify-apk.ps1') -Apk $Apk
