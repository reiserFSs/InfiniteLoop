import ast
import io
import struct
import tempfile
import unittest
import subprocess
import shutil
import re
import shlex
from pathlib import Path
from unittest import mock


ANDROID = Path(__file__).parents[1]


class DistributionTests(unittest.TestCase):
    def test_mod_operation_lock_rejects_overlap_and_releases(self):
        try:
            import fcntl
        except ImportError:
            self.skipTest("flock is unavailable")
        if not shutil.which("flock"):
            self.skipTest("flock is unavailable")
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "mod.lock"
            with lock.open("w") as held:
                fcntl.flock(held, fcntl.LOCK_EX | fcntl.LOCK_NB)
                result = self.run_setup_helper("mod_operation_lock", f"die() {{ exit 77; }}\nmod_operation_lock {shlex.quote(str(lock))}")
                self.assertEqual(77, result.returncode, result.stderr)
            result = self.run_setup_helper("mod_operation_lock", f"die() {{ exit 77; }}\nmod_operation_lock {shlex.quote(str(lock))}")
            self.assertEqual(0, result.returncode, result.stderr)
            result = self.run_setup_helper("mod_operation_lock", f'''die() {{ exit 77; }}
mod_operation_lock {shlex.quote(str(lock))}
export -f die mod_operation_lock
bash -c 'mod_operation_lock "$1"' _ {shlex.quote(str(lock))}
''')
            self.assertEqual(0, result.returncode, result.stderr)

    def run_mongo_bootstrap(self, transport, clock):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        code = re.search(r"(?s)<<'MONGO_BOOTSTRAP'\n(.*?)\nMONGO_BOOTSTRAP\n", setup).group(1)
        with tempfile.TemporaryDirectory() as directory:
            password = Path(directory) / "password"
            password.write_text("a" * 64, encoding="utf-8")
            with mock.patch("sys.argv", ["-", "bootstrap.sock", str(password), "42"]), \
                 mock.patch("socket.AF_UNIX", mock.sentinel.unix_family, create=True), \
                 mock.patch("socket.socket", return_value=transport), mock.patch("os.kill"), \
                 mock.patch("time.monotonic", side_effect=clock), mock.patch("time.sleep"):
                exec(compile(code, "MongoDB bootstrap", "exec"), {})

    def test_mongodb_bootstrap_retries_before_the_socket_is_listening(self):
        transport = mock.MagicMock()
        transport.__enter__.return_value = transport
        transport.connect.side_effect = [FileNotFoundError(), ConnectionRefusedError(), None]
        field = b"\x01ok\x00" + struct.pack("<d", 1.0) + b"\0"
        reply = bytes(5) + struct.pack("<i", len(field) + 4) + field
        transport.makefile.return_value = io.BytesIO(struct.pack("<4i", len(reply) + 16, 1, 1, 2013) + reply)

        self.run_mongo_bootstrap(transport, [100, 100, 101, 102])

        self.assertEqual(3, transport.connect.call_count)
        transport.sendall.assert_called_once()
        self.assertIn(b"updateUser", transport.sendall.call_args.args[0])

    def test_mongodb_bootstrap_stops_retrying_at_the_deadline(self):
        transport = mock.MagicMock()
        transport.__enter__.return_value = transport
        transport.connect.side_effect = ConnectionRefusedError()

        with self.assertRaisesRegex(SystemExit, "Timed out waiting for the private MongoDB socket"):
            self.run_mongo_bootstrap(transport, [100, 100, 130])

        transport.sendall.assert_not_called()

    def run_setup_helper(self, name, body):
        bash = str(Path("C:/Program Files/Git/bin/bash.exe")) if Path("C:/Program Files/Git/bin/bash.exe").exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        delimiters = r"\(\n.*?^\)" if name in ("guest_install", "install_guest_packages", "activate_release", "guest_relay_only") else r"\{\n.*?^\}"
        match = re.search(r"(?ms)^" + name + r"\(\) " + delimiters, setup)
        self.assertIsNotNone(match, f"missing {name} helper")
        helpers = match.group()
        if name == "guest_install":
            helpers = helpers.replace("/mnt/", "$root/mnt/")
        if name == "install_guest_packages":
            helpers = helpers.replace("/mnt/", "$root/mnt/").replace("/var/lib/", "$root/var/lib/")
        return subprocess.run([bash, "-c", "set -e\n" + helpers + "\n" + body], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=15)

    def test_relay_only_rejects_empty_server_before_starting(self):
        result = self.run_setup_helper("guest_relay_only", "die() { echo \"$*\" >&2; exit 1; }\nruntime_control() { echo started; }\nguest_relay_only ''")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Invalid public server address", result.stderr)
        self.assertNotIn("started", result.stdout)

    def test_existing_proot_is_reused_or_reported_broken(self):
        for scenario in ("usable", "broken", "missing"):
            with self.subTest(scenario=scenario):
                result = self.run_setup_helper("ensure_distro", f'''distro=infinite-loop
phase() {{ :; }}
need_network() {{ :; }}
proot-distro() {{
  case "$1" in
    login) [[ {scenario} == usable ]] || {{ echo original-login-error >&2; return 1; }} ;;
    list) [[ {scenario} == missing ]] || printf ' * infinite-loop\\n * ubuntu\\n' ;;
    install) echo "INSTALL:$2:$4" ;;
  esac
}}
ensure_distro
''')
                if scenario == "broken":
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn("original-login-error", result.stderr)
                    self.assertNotIn("INSTALL:", result.stdout)
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual("INSTALL:ubuntu:24.04:infinite-loop" in result.stdout, scenario == "missing")

    def test_runtime_replacement_and_failed_build(self):
        self.require_real_symlinks()
        for scenario in ("success", "failed"):
            with self.subTest(scenario=scenario):
                result = self.run_setup_helper("guest_install", f'''root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
base=$root/base; app=$base/app
mkdir -p "$app/mongo/usr/bin" "$base/venvs/runtime.old" "$base/venvs/runtime.stale" "$base/db" "$base/Mods"
printf old > "$base/venvs/runtime.old/marker"
touch "$app/AscNet.dll" "$base/db/save" "$base/Mods/custom"
printf x > "$app/AscNet.dll"
touch "$app/mongo/usr/bin/mongod"; chmod +x "$app/mongo/usr/bin/mongod"
ln -s "$base/venvs/runtime.old" "$app/.venv"
mkdir -p "$root/src/Configs" "$root/src/table"
printf new > "$root/src/AscNet.dll"; touch "$root/src/relay.py"
tar -czf "$root/payload.tgz" -C "$root/src" .
mkdir -p "$root/mnt/guest-debs" "$root/mnt/mod-builder" "$root/mnt/infinite-loop-stage"
fixture_package=mongodb-org-server_7.0_arm64.deb
printf bundled > "$root/mnt/guest-debs/$fixture_package"
touch "$root/mnt/mod-builder/requirements.lock"
fixture_hash=$(sha256sum < "$root/mnt/guest-debs/$fixture_package" | cut -d' ' -f1)
python3() {{ printf '%s\\t%s\\t7.0\\n' "$fixture_package" "$fixture_hash"; }}
dpkg-deb() {{
  if [[ $1 == -f ]]; then echo 7.0; return; fi
  mkdir -p "$3/usr/bin"
  cp "$2" "$3/usr/bin/mongod"
}}
flock() {{ :; }}
install_guest_packages() {{ :; }}
phase() {{ printf '%s\\n' "$1"; }}
die() {{ echo "$*" >&2; exit 1; }}
install_python_runtime() {{ [[ {scenario} != failed ]]; }}
verify_runtime() {{ :; }}
set +e
(set -e; guest_install "$root/payload.tgz" "$app")
status=$?
set -e
test -f "$base/db/save"
test -f "$base/Mods/custom"
if [[ {scenario} == success ]]; then
  test "$status" = 0
  candidate=$root/mnt/infinite-loop-stage/server
  test -e "$base/venvs/runtime.old/marker"
  test -d "$(readlink -f "$candidate/.venv")"
  test "$(cat "$app/AscNet.dll")" = x
  test "$(cat "$candidate/AscNet.dll")" = new
  test "$(cat "$candidate/mongo/usr/bin/mongod")" = bundled
  test -s "$candidate/.runtime-verified"
else
  test "$status" != 0
  test ! -e "$root/mnt/infinite-loop-stage/server/.runtime-verified"
  test -f "$app/.venv/marker"
  test "$(readlink -f "$app/.venv")" = "$base/venvs/runtime.old"
  test "$(cat "$app/AscNet.dll")" = x
fi
''')
                self.assertEqual(result.returncode, 0, result.stderr)

    def test_system_packages_are_verified_even_with_a_matching_stamp(self):
        prelude = r'''root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
mkdir -p "$root/mnt/guest-debs" "$root/var/lib"
for f in Packages install-roots.txt; do printf x > "$root/mnt/guest-debs/$f"; done
printf '{}' > "$root/mnt/guest-debs/MANIFEST.json"
manifest_id=$(sha256sum < "$root/mnt/guest-debs/MANIFEST.json" | cut -d' ' -f1)
python3() { if [[ $1 == -c ]]; then return 0; fi; echo python3 >> "$root/called"; printf 'pkg\t1\tpkg.deb\n'; }
dpkg-query() { printf 'install ok installed 1'; }
dpkg() { echo dpkg >> "$root/called"; [[ -e $root/healthy ]] || echo '??5.... /usr/bin/example'; }
apt-get() { echo apt-get >> "$root/called"; [[ " $* " == *" install "* ]] && touch "$root/healthy"; return 0; }
phase() { printf '%s\n' "$1"; }
die() { echo "$*" >&2; exit 1; }
'''
        stamped = self.run_setup_helper("install_guest_packages", prelude + '''printf '%s\\n' "$manifest_id" > "$root/var/lib/infinite-loop-packages.id"
set +e
(install_guest_packages 1)
status=$?
set -e
test "$status" = 42
grep -q dpkg "$root/called"
install_guest_packages
grep -q apt-get "$root/called"
test -e "$root/healthy"
''')
        self.assertEqual(stamped.returncode, 0, stamped.stderr)
        missing_documentation = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { printf 'missing     /usr/share/doc/adduser/NEWS.Debian.gz\\nmissing     /usr/share/man/man8/adduser.8.gz\\n'; }
install_guest_packages 1
! grep -q apt-get "$root/called"
''')
        self.assertEqual(missing_documentation.returncode, 0, missing_documentation.stderr)
        repaired_with_missing_documentation = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { if [[ -e $root/healthy ]]; then echo 'missing     /usr/share/doc/adduser/NEWS.Debian.gz'; else echo 'missing     /usr/bin/example'; fi; }
install_guest_packages
test -e "$root/healthy"
''')
        self.assertEqual(repaired_with_missing_documentation.returncode, 0, repaired_with_missing_documentation.stderr)
        for difference in ('missing     /usr/bin/example', '??5??????  /usr/share/doc/adduser/NEWS.Debian.gz'):
            damaged = self.run_setup_helper("install_guest_packages", prelude + f'''dpkg() {{ echo '{difference}'; }}
apt-get() {{ return 0; }}
install_guest_packages
''')
            self.assertNotEqual(damaged.returncode, 0)
            self.assertIn(difference, damaged.stderr)
        remaining_difference = self.run_setup_helper("install_guest_packages", prelude + '''apt-get() { return 0; }
install_guest_packages
''')
        self.assertNotEqual(remaining_difference.returncode, 0)
        self.assertIn("??5.... /usr/bin/example", remaining_difference.stderr)
        failed_verification = self.run_setup_helper("install_guest_packages", prelude + '''dpkg() { echo 'verification command failed'; return 1; }
install_guest_packages
''')
        self.assertNotEqual(failed_verification.returncode, 0)
        self.assertIn("verification command failed", failed_verification.stderr)
        bad_version = self.run_setup_helper("install_guest_packages", prelude + '''dpkg-query() { printf 'install ok installed wrong'; }
install_guest_packages
''')
        self.assertNotEqual(bad_version.returncode, 0)
        self.assertIn("Package was not installed at the release version", bad_version.stderr)
        fresh = self.run_setup_helper("install_guest_packages", prelude + '''printf stale > "$root/var/lib/infinite-loop-packages.id"
touch "$root/healthy"
install_guest_packages
grep -q python3 "$root/called"
grep -q dpkg "$root/called"
! grep -q apt-get "$root/called"
''')
        self.assertEqual(fresh.returncode, 0, fresh.stderr)

    def test_install_unpacks_from_termux_and_the_guest_unpacks_only_as_a_fallback(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        host = setup[setup.index("unpack_payloads() {"):setup.index("debs=(--bind")]
        self.assertIn('dpkg-deb -x "$deb" "$stage/mongo"', host)
        self.assertIn('tar -xzpf "$payload" --no-same-owner -C "$stage/server"', host)
        self.assertIn('[[ -f $deb && $(sha256sum < "$deb" | cut -d\' \' -f1) == "$expected" ]] || return 1', host)
        self.assertIn(': > "$stage/.unpacked"', host)
        self.assertIn('if ! unpack_payloads 2>/dev/null; then rm -rf -- "$stage/server" "$stage/mongo" "$stage/.unpacked"; fi', host)
        guest = setup[setup.index("guest_install() ("):setup.index("enable_client_debug() {")]
        self.assertIn("if [[ -e $stage/.unpacked && -s $stage/server/AscNet.dll ]]; then", guest)
        self.assertIn('tar -xzf "$payload" --no-same-owner -C "$stage/server"', guest)

    def test_system_view_is_copied_natively_with_the_guest_snapshot_as_fallback(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        snapshot = setup[setup.index('rootfs=${PREFIX:-/data/data/com.termux/files/usr}'):setup.index("system_bind=()\n        bind_system")]
        self.assertIn('cp -a -- "$rootfs/usr" "$rootfs/etc" "$rootfs/var" "$stage/system/"', snapshot)
        self.assertIn("snapshot-system", snapshot)
        self.assertLess(snapshot.index("cp -a --"), snapshot.index("snapshot-system"))

    def test_start_skips_the_full_runtime_check_only_for_an_install_that_verified_itself(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        control = setup[setup.index("runtime_control() {"):setup.index("publish_runtime() {")]
        self.assertIn("if [[ -s $app/.runtime-verified ]]; then", control)
        self.assertIn("-x $app/.venv/bin/python", control)
        self.assertIn('verify_runtime "$app"', control)
        self.assertLess(control.index("-x $app/.venv/bin/python"), control.index('verify_runtime "$app"'))

    def require_real_symlinks(self):
        bash = str(Path("C:/Program Files/Git/bin/bash.exe")) if Path("C:/Program Files/Git/bin/bash.exe").exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        probe = subprocess.run([bash, "-c", 'd=$(mktemp -d); mkdir "$d/target"; ln -s "$d/target" "$d/link"; test -L "$d/link"; result=$?; rm -rf "$d"; exit "$result"'], capture_output=True)
        if probe.returncode:
            self.skipTest("bash does not provide real symlinks")

    def test_install_always_replaces_the_server_payload(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        install = setup[setup.index("guest_install() ("):setup.index("enable_client_debug() {")]
        self.assertNotIn("if [[ -s $app/AscNet.dll && -x $app/mongo/usr/bin/mongod ]]", install)
        self.assertIn('tar -xzf "$payload" --no-same-owner -C "$stage/server"', install)
        self.assertIn('["mongodb"]', install)
        self.assertIn('$(sha256sum < "$deb" | cut -d\' \' -f1) == "$expected" && $(dpkg-deb -f "$deb" Version) == "$version"', install)
        self.assertIn('dpkg-deb -x "$deb" "$stage/mongo"', install)
        self.assertIn('mv "$stage/mongo" "$stage/server/mongo"', install)
        self.assertIn('> "$stage/server/.runtime-verified"', install)
        self.assertIn('mv -Tf -- "$next" "$release"', setup)

    def test_mod_application_checks_shizuku_once_not_before_every_command(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("apply_mods() {"):setup.index("\nprune_releases() {")]
        self.assertRegex(body, r'rish/rish" \\\n\s+stop ')
        for verb in ("discover", "remove", "stage", "install"):
            with self.subTest(command=verb):
                self.assertRegex(body, rf'rish/rish" --verified \\\n\s+{verb} ')

    def test_the_database_keeps_a_small_cache_and_no_diagnostic_collector(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("start_database() {"):setup.index("# The relay does not need MongoDB")]
        start = body[body.index('"$mongod" --auth'):]
        start = start[:start.index("&\n")]
        self.assertIn("--wiredTigerCacheSizeGB 0.25", start)
        self.assertIn("--setParameter diagnosticDataCollectionEnabled=false", start)

    def test_shizuku_status_tells_stopped_from_unknown(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("shizuku-status)"):]
        body = body[:body.index(";;")]
        self.assertIn('-c id', body)
        self.assertIn("uid=2000(", body)
        self.assertIn("for attempt in 1 2 3", body)
        self.assertIn("Server is not running", body)
        self.assertIn("state=unknown", body)
        self.assertIn("state=running", body)

    def test_mod_application_does_not_need_running_services(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        body = setup[setup.index("apply_mods() {"):setup.index("\nprune_releases() {")]
        self.assertNotIn("listening ", body)
        self.assertIn('"$python" -c "import UnityPy, Crypto"', body)
        self.assertIn("stage --package", body)
        self.assertIn("install --package", body)
        launcher = (ANDROID / "launcher/app/src/main/java/jp/cradle/link/MainActivity.java").read_text(encoding="utf-8")
        mod_entry = launcher[launcher.index("private void runTermuxMods("):launcher.index("private void", launcher.index("private void runTermuxMods(") + 1)]
        self.assertNotIn("onlineServices", mod_entry)
        self.assertNotIn("prepareVpn", mod_entry)
        self.assertIn("termuxReadyForCommand()", mod_entry)
        self.assertIn("TERMUX_RUN_PERMISSION", mod_entry)

    def test_gate_origin_validation_rejects_unintended_destinations(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        validator = setup.split("<<'GATE_URL_CHECK'\n", 1)[1].split("\nGATE_URL_CHECK", 1)[0]
        for address in ("http://127.0.0.1:8080", "https://example.org:443", "http://[::1]:8080"):
            with self.subTest(address=address):
                self.assertEqual(0, subprocess.run(["python3", "-c", validator, address], capture_output=True).returncode)
        for address in ("http://example.org/path", "https://user@example.org", "https://example.org?token=x", "https://example.org#x", "http://example.org:0", "http://example.org:99999", "http://example.org\n@evil.test"):
            with self.subTest(address=address):
                self.assertNotEqual(0, subprocess.run(["python3", "-c", validator, address], capture_output=True).returncode)

    def test_setup_installs_and_runs_modctl(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertIn('runtime/modctl.py', setup)
        self.assertIn('runtime/rish/rish_shizuku.dex', setup)
        self.assertIn('mod-probe)', setup)
        self.assertIn('mod-install|mod-remove)', setup)
        self.assertIn('mod-apply)', setup)
        self.assertIn('bundle_args=(--bundle "$3")', setup)
        self.assertIn('pgr_gm_bundle.py', setup)
        self.assertIn('"$termux_dir/Mods"', setup)
        self.assertIn("ASCNET_GATE_FALLBACK_USERNAME='player' ASCNET_ANDROID_LOCAL_MODE=1", setup)
        self.assertIn("unitypy-1.25.2-cp312-cp312-linux_aarch64.whl", setup)
        self.assertIn("requirements.lock", setup)
        self.assertIn("--require-hashes", setup)
        self.assertIn("pip check", setup)
        self.assertNotIn("pip install --upgrade pip", setup)
        self.assertIn("moddetect-aarch64", setup)
        self.assertNotIn("build-essential", setup)
        self.assertNotIn("python3-dev", setup)
        self.assertNotIn("e6b53fac297abd1a.uab", setup)

    def test_pack_includes_runtime(self):
        pack = (ANDROID / "pack.ps1").read_text(encoding="utf-8")
        self.assertIn("runtime", pack)
        self.assertIn("pgr_gm_bundle.py", pack)
        self.assertIn("'Mods'", pack)
        self.assertIn("runtime", pack)

    def test_setup_phase_order_is_stable(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        for phases in (("Dependencies installed", "Runtime verified"), ("MongoDB online", "Relay online", "AscNet online")):
            positions = [setup.index(phase) for phase in phases]
            self.assertEqual(sorted(positions), positions)
        self.assertLess(setup.index('mv -Tf -- "$next" "$release"'), setup.index("phase 'Setup complete'"))


    def test_setup_and_start_failures_are_logged(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertNotIn("local control=/mnt/infinite-loop-control", setup)
        self.assertIn("status=failed", setup)
        self.assertIn("line=%s", setup)
        self.assertIn("command=%s", setup)
        self.assertIn('MongoDB:$db_pid:27017', setup)
        self.assertIn('Relay:$relay_pid:18084', setup)
        self.assertIn('AscNet:$game_pid:8080', setup)
        self.assertIn('$name exited unexpectedly (exit $code)', setup)
        self.assertIn('install|start|relay-only|maintenance|client-log|mod-probe|mod-install|mod-remove|mod-apply)', setup)
        self.assertIn('rm -f -- "$work_log" "$share/$log_name.log"', setup)
        self.assertIn('| tee "$work_log"', setup)
        self.assertIn('cp -f -- "$work_log" "$share/$1" 2>/dev/null || true', setup)
        self.assertIn('[[ $log_name != start-cradle ]]', setup)
        self.assertIn('--bind "$log_dir:/mnt/infinite-loop-logs"', setup)
        self.assertIn('> "$logs/relay.log"', setup)
        self.assertIn('> "$logs/mongodb.log"', setup)
        self.assertIn('client-log)', setup)
        self.assertIn('publish "$log_name.log"', setup)
        self.assertIn('if ! detect_output=$(python3', setup)
        self.assertIn('printf \'%s\\n\' "$detect_output" >&2', setup)

    def test_install_needs_nothing_from_the_network_inside_the_guest(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        guest = setup[setup.index("install_python_runtime() {"):setup.index("enable_client_debug() {")]
        # Python wheels and Ubuntu packages come from the release, never from PyPI or the Ubuntu mirrors.
        self.assertIn("--no-index --find-links /mnt/mod-builder/wheels", guest)
        self.assertIn("--require-hashes", guest)
        self.assertIn("Dir::Etc::sourcelist", guest)
        self.assertIn("file:%s ./", guest)
        for network in ("curl", "wget", "apt-cache", "pgp.mongodb.com", "repo.mongodb.org", "ports.ubuntu.com", "pypi.org",
                        "gpg --", "apt-get download", "apt-get satisfy"):
            self.assertNotIn(network, guest)
        self.assertNotIn("apt-get install -y --no-install-recommends curl", setup)
        # What still needs Termux's network is checked first, in seconds, with a message that names the host.
        self.assertIn("--connect-timeout 5 --max-time 10", setup)
        self.assertIn("Network check failed: could not resolve host", setup)
        self.assertIn("need_network 'Ubuntu image'", setup)
        self.assertIn('if (( ${#packages[@]} )); then pkg install -y "${packages[@]}"; fi', setup)
        self.assertNotIn('> "$sources"', setup)
        self.assertIn('debs=(--bind "$script_dir/runtime/debs:/mnt/guest-debs")', setup)
        self.assertIn('install -m 0600 "$script_dir"/runtime/wheels/*.whl', setup)
        bundle = ast.parse((ANDROID / "debbundle.py").read_text(encoding="utf-8"))
        roots = next(ast.literal_eval(node.value) for node in bundle.body
                     if isinstance(node, ast.Assign) and any(isinstance(target, ast.Name) and target.id == "ROOTS"
                                                            for target in node.targets))
        self.assertIn("aspnetcore-runtime-8.0", roots)
        self.assertNotIn("aspnetcore-runtime-10.0", roots)
        self.assertIn('read -r -a roots < "$repo/install-roots.txt"', guest)
        self.assertIn('manifest["packages"]', guest)
        self.assertIn('apt-get "${apt[@]}" install -y --reinstall --allow-downgrades --no-install-recommends "${repairs[@]}"', guest)
        self.assertNotIn("aspnetcore-runtime-10.0", setup)

    def test_one_database_folder_is_never_created_or_removed_by_install(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertEqual(3, setup.count('"$base/db"'), "only mkdir and both mongod modes name the database folder")
        self.assertNotIn('"$base/db"', setup[setup.index("guest_install()"):setup.index("enable_client_debug()")])
        self.assertNotRegex(setup, r"rm[^\n]*\bdb\b")
        self.assertNotRegex(setup, r"mv[^\n]*/db\b")

    def test_runtime_recovery_contract(self):
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertNotIn('rm -rf "$termux_dir/Mods"', setup)
        self.assertIn('for managed_mod in "$script_dir"/Mods/*', setup)
        self.assertIn('cp -R -- "$managed_mod" "$stage/Mods/"', setup)
        self.assertNotIn('Incomplete runtime exists at $app', setup)
        self.assertIn('snapshot-system', setup)
        self.assertIn('mv -Tf -- "$next" "$release"', setup)
        self.assertIn('new_venv=', setup)
        self.assertIn('sys.version_info[:2] == (3, 12)', setup)
        self.assertIn('platform.machine() in ("aarch64", "arm64")', setup)
        self.assertIn('verify_runtime "$app"', setup[setup.index('runtime_control()'):])
        self.assertNotIn('mongodb.log.tmp', setup)
        self.assertNotIn('relay.log.tmp', setup)
        self.assertIn('[[ -d $logs ]] || logs=$base', setup)
        self.assertIn('BASH_LINENO[0]', setup)
        self.assertNotIn('login "$distro" -- /usr/bin/true 2>/dev/null', setup)

    def test_service_exit_reports_status(self):
        git_bash = Path("C:/Program Files/Git/bin/bash.exe")
        bash = str(git_bash) if git_bash.exists() else shutil.which("bash")
        if not bash:
            self.skipTest("bash is unavailable")
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        helpers = setup[setup.index("failure() {"):setup.index("phase() {")]
        script = "current_phase=test\n" + helpers + "\nbash -c 'exit 7' & pid=$!\nwaited=0\nwhile process_alive $pid; do sleep 0.01; done\nservice_exited TestService $pid\n"
        result = subprocess.run([bash, "-c", script], text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=10)
        self.assertEqual(1, result.returncode)
        self.assertIn("TestService exited unexpectedly (exit 7)", result.stderr)

    def test_start_enables_client_debug_for_mods(self):
        import json, sys, tempfile
        with tempfile.TemporaryDirectory() as directory:
            app = Path(directory)
            (app / ".venv" / "bin").mkdir(parents=True)
            (app / "Configs").mkdir()
            python = app / ".venv" / "bin" / "python"
            python.write_text('#!/bin/sh\nexec "' + Path(sys.executable).as_posix() + '" "$@"\n', encoding="utf-8", newline="\n")
            python.chmod(0o755)
            config = app / "Configs" / "config.json"
            config.write_bytes(b'{\r\n  "SkipCommonGuides": true,\r\n  "VerboseLevel": 1\r\n}\r\n')
            call = 'enable_client_debug "' + config.as_posix() + '"\n'
            result = self.run_setup_helper("enable_client_debug", 'app="' + app.as_posix() + '"\n' + call + call)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual({"SkipCommonGuides": True, "VerboseLevel": 1, "Client": {"Debug": True}}, json.loads(config.read_text(encoding="utf-8")))
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        self.assertLess(setup.index('enable_client_debug "$app/Configs/config.json"'), setup.index("phase 'Starting AscNet' running"))

    def test_failed_config_write_leaves_original_intact(self):
        import errno, json, sys
        setup = (ANDROID / "setup.sh").read_text(encoding="utf-8")
        script = re.search(r"(?s)enable_client_debug\(\) \{.*?<<'PY'\n(.*?)\nPY\n", setup).group(1)
        def no_space(value, target, **kwargs):
            target.write('{"partial":')
            raise OSError(errno.ENOSPC, "No space left on device")
        with tempfile.TemporaryDirectory() as temporary:
            config = Path(temporary) / "config.json"
            original = b'{"Client":{"Debug":false},"custom":1}'
            config.write_bytes(original)
            with mock.patch.object(sys, "argv", ["-", str(config)]), mock.patch.object(json, "dump", no_space), self.assertRaises(OSError):
                exec(compile(script, "enable_client_debug", "exec"), {})
            self.assertEqual(original, config.read_bytes())
            self.assertEqual([config], list(config.parent.iterdir()))

    @unittest.skipUnless(shutil.which("flock"), "needs flock")
    def test_start_binds_private_log_directory_when_downloads_unavailable(self):
        import os
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            shared = root / "shared"
            shared.touch()
            setup = root / "setup.sh"
            setup.write_text((ANDROID / "setup.sh").read_text(encoding="utf-8").replace("/sdcard/Download", shared.as_posix()))
            proot = root / "proot-distro"
            proot.write_text('#!/bin/sh\nprintf "%s\\n" "$@"\n')
            proot.chmod(0o755)
            env = dict(os.environ, HOME=str(root), PATH=str(root) + os.pathsep + os.environ["PATH"])
            result = subprocess.run(["bash", str(setup), "start"], env=env, capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            log_dir = root / ".cache/infinite-loop-logs"
            self.assertIn(str(log_dir) + ":/mnt/infinite-loop-logs", result.stdout)
            self.assertTrue((log_dir / "start-cradle.log").is_file())


if __name__ == "__main__":
    unittest.main()
