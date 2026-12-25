#!/usr/bin/env bash
# Builds runtime/ on an ARM64 Ubuntu 24.04 runner: the two native pieces and the offline packages every phone installs
# from. android-release.yml calls it, and its cache key covers this file and the sources below, not the workflow: a
# rebuilt runtime gets a new id, and then every phone downloads all of it again.
set -euo pipefail
cd "$(dirname "$0")/../.."
work=${RUNNER_TEMP:-$(mktemp -d)}

group() { echo "::group::$1"; }
endgroup() { echo "::endgroup::"; }

group "Packages this build needs"
sudo apt-get update
sudo apt-get install -y --no-install-recommends musl-tools ubuntu-keyring gnupg
rustup target add aarch64-unknown-linux-musl
python -m pip install --upgrade pip setuptools wheel
endgroup

group "Mod detector"
cargo build --release --locked --manifest-path Android/moddetect/Cargo.toml --target aarch64-unknown-linux-musl
mkdir -p runtime
cp Android/moddetect/target/aarch64-unknown-linux-musl/release/ascnet-moddetect runtime/moddetect-aarch64
# Static: no dynamic loader, so it runs wherever the phone's kernel does.
if readelf -l runtime/moddetect-aarch64 | grep -q INTERP; then echo "the mod detector is not static"; exit 1; fi
endgroup

group "Offline Python and Ubuntu packages"
python Android/wheelhouse.py build --pins Android/runtime/requirements.txt \
  --wheels runtime/wheels --lock runtime/requirements.lock
python Android/wheelhouse.py native --wheels runtime/wheels --lock runtime/requirements.lock
python Android/debbundle.py build --out runtime/debs
docker run --rm --network none --platform linux/arm64 \
  -v "$PWD/runtime/debs:/repo:ro" ubuntu:24.04 bash -ec '
    printf "%s\n" "deb [trusted=yes] file:/repo ./" >/tmp/ascnet.list
    apt=(-o Dir::Etc::sourcelist=/tmp/ascnet.list -o Dir::Etc::sourceparts=- -o Acquire::Languages=none)
    apt-get "${apt[@]}" update
    read -r -a roots </repo/install-roots.txt
    apt-get "${apt[@]}" install -y --no-install-recommends "${roots[@]}"
    dpkg-deb -x /repo/mongodb-org-server_*_arm64.deb /tmp/mongo
    /tmp/mongo/usr/bin/mongod --version
    dotnet --list-runtimes | grep Microsoft.AspNetCore.App
    python3 -m venv /tmp/venv
    # Storage the guest packages add to Ubuntu, for the free-space check.
    du -smx / | sed "s/^/storage MB: guest system /"
  '
endgroup

group "Termux packages and the Ubuntu image"
# The same ubuntu:24.04 the guest packages were resolved against above, saved as an OCI archive that proot-distro
# installs from a local path.
docker pull --platform linux/arm64 ubuntu:24.04
docker image inspect ubuntu:24.04 --format '{{.Os}}/{{.Architecture}} {{json .RepoDigests}}'
docker save ubuntu:24.04 | gzip -9n > "$work/ubuntu-24.04.oci.tar.gz"
python Android/termuxbundle.py build --out runtime/termux --image "$work/ubuntu-24.04.oci.tar.gz"
python Android/termuxbundle.py check --out runtime/termux
endgroup

# The bundle installs in a real Termux with no network, the way setup.sh installs it on a fresh phone. Only a warning
# here: the termux-smoke jobs install the finished package the same way and do fail.
group "Install the Termux bundle offline"
docker run --rm --network none --privileged -v "$PWD/runtime/termux:/repo:ro" termux/termux-docker:aarch64 \
  bash -ec '
    state=$(mktemp -d); mkdir -p "$state/lists/partial"
    printf "%s\n" "deb [trusted=yes] file:/repo ./" >"$state/sources.list"
    apt=(-o Dir::Etc::sourcelist="$state/sources.list" -o Dir::Etc::sourceparts=- -o Dir::State::lists="$state/lists" -o Acquire::Languages=none)
    apt-get "${apt[@]}" update
    read -r -a roots </repo/install-roots.txt
    DEBIAN_FRONTEND=noninteractive apt-get "${apt[@]}" install -y --no-install-recommends "${roots[@]}"
    command -v proot-distro flock python3
    python3 -c "import ssl, sqlite3, venv; print(\"python ok\")"
    proot-distro --version || true
    proot-distro install /repo/rootfs/ubuntu-24.04.oci.tar.gz --name il-test
    proot-distro login il-test -- /bin/sh -c ". /etc/os-release; echo guest \$PRETTY_NAME"
    # Storage a first install takes in Termux (packages and the bare Ubuntu container), for the free-space check.
    du -sm "$PREFIX" "$PREFIX/var/lib/proot-distro" | sed "s/^/storage MB: /"
  ' || echo "::warning::The Termux bundle did not install offline."
endgroup
