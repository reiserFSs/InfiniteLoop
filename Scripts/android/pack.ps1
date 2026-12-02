param([Parameter(Mandatory)][string] $OutputDirectory, [string] $Gradle = 'gradle')
$ErrorActionPreference = 'Stop'

function Invoke-Checked([string] $Tool, [string[]] $Arguments) {
    & $Tool @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool exited with $LASTEXITCODE" }
}

$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$out = (Resolve-Path -LiteralPath $OutputDirectory).Path
$stage = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) ('infinite-loop-' + [guid]::NewGuid()))).FullName

Invoke-Checked dotnet @('publish', (Join-Path $root 'AscNet/AscNet.csproj'), '-c', 'Release', '-r', 'linux-arm64',
    '--self-contained', 'false', '-o', $stage, '--nologo')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'relay.py') -Destination (Join-Path $stage 'relay.py')
if (Get-ChildItem -LiteralPath $stage -Recurse -Force -File | Where-Object {
    $_.Extension -in '.pcap','.pcapng','.wt','.bson','.log','.apk'
}) { throw "Unexpected runtime material in $stage" }
Invoke-Checked tar @('-czf', (Join-Path $out 'server-arm64.tar.gz'), '-C', $stage, '.')

$launcher = Join-Path $PSScriptRoot 'launcher'
Invoke-Checked $Gradle @('-p', $launcher, ':app:assembleDebug', '--console=plain', '--no-daemon')
Copy-Item -LiteralPath (Join-Path $launcher 'app/build/outputs/apk/debug/app-debug.apk') -Destination (Join-Path $out 'Infinite-Loop.apk')
$setup = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'setup.sh')).Replace("`r`n", "`n")
[IO.File]::WriteAllText((Join-Path $out 'setup.sh'), $setup, [Text.UTF8Encoding]::new($false))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $out
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'runtime') -Destination (Join-Path $out 'runtime') -Recurse
Get-FileHash -LiteralPath (Join-Path $out 'server-arm64.tar.gz'), (Join-Path $out 'Infinite-Loop.apk') -Algorithm SHA256
Write-Output "Temporary publish directory: $stage"
