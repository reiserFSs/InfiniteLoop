param([Parameter(Mandatory)][string] $Archive, [string] $Revision, [string] $SourceDirectory = (Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference = 'Stop'
if ($Revision -and $Revision -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Invalid server revision.' }
$publish = Join-Path ([IO.Path]::GetTempPath()) ('infinite-loop-server-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $publish
try {
    & dotnet publish (Join-Path $SourceDirectory 'AscNet/AscNet.csproj') -c Release -r linux-arm64 --self-contained false -o $publish --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish exited with $LASTEXITCODE" }
    $relay = Join-Path $SourceDirectory 'Android/relay.py'
    if (-not (Test-Path -LiteralPath $relay)) { $relay = Join-Path $SourceDirectory 'Scripts/android/relay.py' }
    Copy-Item -LiteralPath $relay -Destination (Join-Path $publish 'relay.py')
    if ($Revision) { [IO.File]::WriteAllText((Join-Path $publish 'server-revision'), $Revision + "`n", [Text.UTF8Encoding]::new($false)) }
    if (Get-ChildItem -LiteralPath $publish -Recurse -Force -File | Where-Object {
        $_.Extension -in '.pcap','.pcapng','.wt','.bson','.log','.apk'
    }) { throw "Unexpected runtime material in $publish" }
    foreach ($file in 'AscNet.dll', 'AscNet.runtimeconfig.json', 'AscNet.deps.json', 'Configs', 'table') {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $file))) { throw "Missing server content: $file" }
    }
    & tar -czf $Archive -C $publish .
    if ($LASTEXITCODE -ne 0) { throw "tar exited with $LASTEXITCODE" }
} finally {
    Remove-Item -LiteralPath $publish -Recurse -Force
}
