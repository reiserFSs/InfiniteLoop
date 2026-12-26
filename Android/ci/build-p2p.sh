#!/usr/bin/env bash
# Builds online play (AscNet.P2P) as a static ARM64 Linux program, p2p/ascnet-p2p-aarch64. android-release.yml and
# android-server.yml both use it, with one cache whose key covers this file and AscNet.P2P.
set -euo pipefail
cd "$(dirname "$0")/../.."
export CC_aarch64_unknown_linux_musl=musl-gcc
export CARGO_PROFILE_RELEASE_OPT_LEVEL=s CARGO_PROFILE_RELEASE_LTO=thin CARGO_PROFILE_RELEASE_STRIP=symbols
sudo apt-get update
sudo apt-get install -y --no-install-recommends musl-tools
rustup target add aarch64-unknown-linux-musl
cargo build --release --locked --manifest-path AscNet.P2P/Cargo.toml --target aarch64-unknown-linux-musl
mkdir -p p2p
cp AscNet.P2P/target/aarch64-unknown-linux-musl/release/ascnet-p2p p2p/ascnet-p2p-aarch64
mkdir -p p2p/licenses/netwatch
cp AscNet.P2P/vendor/netwatch/LICENSE-{APACHE,MIT} p2p/licenses/netwatch/
# Static: no dynamic loader, so it does not depend on the guest's libraries.
if readelf -l p2p/ascnet-p2p-aarch64 | grep -q INTERP; then echo "the online play program is not static"; exit 1; fi
ls -l p2p
