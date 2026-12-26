param([Parameter(Mandatory)][string] $Archive, [string] $Revision, [string] $SourceDirectory = (Split-Path $PSScriptRoot -Parent),
    [string] $PartsDirectory, [string] $Manifest, [string] $P2pBinary)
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
    $outbound = Join-Path $SourceDirectory 'Android/outbound_proxy.py'
    if (Test-Path -LiteralPath $outbound) { Copy-Item -LiteralPath $outbound -Destination (Join-Path $publish 'outbound_proxy.py') }
    if ($P2pBinary) {
        if (-not (Test-Path -LiteralPath $P2pBinary -PathType Leaf)) { throw 'P2P binary is missing.' }
        Copy-Item -LiteralPath $P2pBinary -Destination (Join-Path $publish 'ascnet-p2p-aarch64')
        $licenses = Join-Path $publish 'licenses/netwatch'
        $null = New-Item -ItemType Directory -Force -Path $licenses
        $sourceLicenses = Join-Path $PSScriptRoot '../AscNet.P2P/vendor/netwatch'
        foreach ($name in 'LICENSE-APACHE', 'LICENSE-MIT') {
            Copy-Item -LiteralPath (Join-Path $sourceLicenses $name) -Destination $licenses
        }
        if (-not $IsWindows) {
            & chmod 755 (Join-Path $publish 'ascnet-p2p-aarch64')
            if ($LASTEXITCODE -ne 0) { throw 'Could not mark P2P binary executable.' }
        }
    }
    if ($Revision) { [IO.File]::WriteAllText((Join-Path $publish 'server-revision'), $Revision + "`n", [Text.UTF8Encoding]::new($false)) }
    if (Get-ChildItem -LiteralPath $publish -Recurse -Force -File | Where-Object {
        $_.Extension -in '.pcap','.pcapng','.wt','.bson','.log','.apk'
    }) { throw "Unexpected runtime material in $publish" }
    foreach ($file in 'AscNet.dll', 'AscNet.runtimeconfig.json', 'AscNet.deps.json', 'Configs', 'table') {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $file))) { throw "Missing server content: $file" }
    }
    # The archive is the concatenation of separately downloadable parts (server_parts.py): an app that has the unchanged
    # parts downloads only the rest. Without -PartsDirectory the parts are made and thrown away.
    $parts = if ($PartsDirectory) { $PartsDirectory } else { Join-Path ([IO.Path]::GetTempPath()) ('infinite-loop-parts-' + [guid]::NewGuid()) }
    $list = if ($Manifest) { $Manifest } else { Join-Path $parts 'server.parts' }
    $python = if ($env:ASCNET_PYTHON) { $env:ASCNET_PYTHON } elseif (Get-Command python3 -ErrorAction SilentlyContinue) { 'python3' } else { 'python' }
    & $python (Join-Path $PSScriptRoot 'server_parts.py') pack $publish $Archive --parts-dir $parts --manifest $list
    if ($LASTEXITCODE -ne 0) { throw "server_parts.py exited with $LASTEXITCODE" }
} finally {
    Remove-Item -LiteralPath $publish -Recurse -Force
    if (-not $PartsDirectory -and $parts -and (Test-Path -LiteralPath $parts)) { Remove-Item -LiteralPath $parts -Recurse -Force }
}
