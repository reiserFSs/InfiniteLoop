import errno
import importlib.abc
from http.server import BaseHTTPRequestHandler, HTTPServer
import io
import multiprocessing
import os
from pathlib import Path
import queue
import runpy
import socket
import sys
import threading
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

import run_steam


class FakeMsvcrt(ModuleType):
    LK_NBLCK = 1
    LK_UNLCK = 2

    def __init__(self, failures=0):
        super().__init__("msvcrt")
        self.failures = failures
        self.calls = []

    def locking(self, fd, mode, length):
        self.calls.append((fd, mode, length))
        if mode == self.LK_NBLCK and self.failures:
            self.failures -= 1
            raise OSError(errno.EACCES, "lock is held")


class BlockFcntl(importlib.abc.MetaPathFinder):
    def find_spec(self, fullname, path=None, target=None):
        if fullname == "fcntl":
            raise ModuleNotFoundError("No module named 'fcntl'", name="fcntl")
        return None


def hold_build_lock(root, entered, release):
    run_steam.ROOT = Path(root)
    with run_steam.serialized_build_lock():
        entered.put(os.getpid())
        release.get(timeout=5)


class PasswordHelpTests(unittest.TestCase):
    def test_help_hides_password_environment_default(self):
        password = "synthetic-help-password"
        with (
            patch.dict(os.environ, {"ASCNET_PASSWORD": password}),
            patch.object(sys, "argv", ["run_steam.py", "--help"]),
            patch("sys.stdout", new_callable=io.StringIO) as stdout,
        ):
            with self.assertRaises(SystemExit) as exit_context:
                run_steam.parse_args()
        self.assertEqual(0, exit_context.exception.code)
        self.assertIn("--ascnet-password", stdout.getvalue())
        self.assertNotIn(password, stdout.getvalue())
        with (
            patch.dict(os.environ, {"ASCNET_PASSWORD": password}),
            patch.object(sys, "argv", ["run_steam.py"]),
        ):
            self.assertEqual(password, run_steam.parse_args().ascnet_password)


class GateFallbackUsernameTests(unittest.TestCase):
    def args(self, fallback, *, no_ensure_account):
        return SimpleNamespace(
            gate_fallback_username=fallback,
            no_ensure_account=no_ensure_account,
            ascnet_username="test",
        )

    def test_normal_run_defaults_to_ascnet_username(self):
        self.assertEqual("test", run_steam.gate_fallback_username(self.args(None, no_ensure_account=False)))

    def test_no_ensure_account_disables_omitted_fallback(self):
        self.assertIsNone(run_steam.gate_fallback_username(self.args(None, no_ensure_account=True)))

    def test_explicit_fallback_wins_under_no_ensure_account(self):
        for fallback in ("fallback", ""):
            with self.subTest(fallback=fallback):
                self.assertEqual(fallback, run_steam.gate_fallback_username(self.args(fallback, no_ensure_account=True)))


class RunnerOwnedHttpTests(unittest.TestCase):
    def test_post_json_ignores_inherited_http_proxy(self):
        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                body = b'{"ok": true}'
                self.send_response(200)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def log_message(self, format, *args):
                pass

        with HTTPServer(("127.0.0.1", 0), Handler) as server, socket.socket() as dead_proxy:
            dead_proxy.bind(("127.0.0.1", 0))
            thread = threading.Thread(target=server.serve_forever)
            thread.start()
            env = os.environ.copy()
            proxy = f"http://127.0.0.1:{dead_proxy.getsockname()[1]}"
            env.update(HTTP_PROXY=proxy, http_proxy=proxy)
            env.pop("NO_PROXY", None)
            env.pop("no_proxy", None)
            try:
                with patch.dict(os.environ, env, clear=True):
                    self.assertEqual(
                        {"ok": True},
                        run_steam.post_json(f"http://127.0.0.1:{server.server_port}/", {}, timeout=1),
                    )
            finally:
                server.shutdown()
                thread.join()


class WindowsBuildLockTests(unittest.TestCase):
    def test_help_imports_when_fcntl_is_unavailable(self):
        fake_msvcrt = FakeMsvcrt()
        blocker = BlockFcntl()
        saved_fcntl = sys.modules.pop("fcntl", None)
        sys.meta_path.insert(0, blocker)
        try:
            with (
                patch.object(sys, "platform", "win32"),
                patch.dict(sys.modules, {"msvcrt": fake_msvcrt}),
                patch.object(sys, "argv", ["run_steam.py", "--help"]),
                patch("sys.stdout", new_callable=io.StringIO) as stdout,
            ):
                with self.assertRaises(SystemExit) as exit_context:
                    runpy.run_path("run_steam.py", run_name="__main__")
            self.assertEqual(0, exit_context.exception.code)
            self.assertIn("--with-mongo", stdout.getvalue())
        finally:
            sys.meta_path.remove(blocker)
            if saved_fcntl is not None:
                sys.modules["fcntl"] = saved_fcntl

    def test_windows_lock_retries_and_unlocks(self):
        fake_msvcrt = FakeMsvcrt(failures=1)
        with tempfile.TemporaryDirectory() as root:
            with (
                patch.object(run_steam.sys, "platform", "win32"),
                patch.object(run_steam, "msvcrt", fake_msvcrt, create=True),
                patch.object(run_steam, "ROOT", Path(root)),
                patch.object(run_steam.time, "sleep") as sleep,
            ):
                with run_steam.serialized_build_lock():
                    lock_path = Path(root) / ".runtime" / "ascnet-build.lock"
                    self.assertEqual(b"\0", lock_path.read_bytes())

        self.assertEqual([fake_msvcrt.LK_NBLCK, fake_msvcrt.LK_NBLCK, fake_msvcrt.LK_UNLCK], [call[1] for call in fake_msvcrt.calls])
        self.assertTrue(all(call[2] == 1 for call in fake_msvcrt.calls))
        sleep.assert_called_once_with(0.05)

    def test_windows_lock_unlocks_after_exception(self):
        fake_msvcrt = FakeMsvcrt()
        with tempfile.TemporaryDirectory() as root:
            with (
                patch.object(run_steam.sys, "platform", "win32"),
                patch.object(run_steam, "msvcrt", fake_msvcrt, create=True),
                patch.object(run_steam, "ROOT", Path(root)),
            ):
                with self.assertRaisesRegex(RuntimeError, "build failed"):
                    with run_steam.serialized_build_lock():
                        raise RuntimeError("build failed")

        self.assertEqual([fake_msvcrt.LK_NBLCK, fake_msvcrt.LK_UNLCK], [call[1] for call in fake_msvcrt.calls])


class UnixBuildLockTests(unittest.TestCase):
    def test_build_lock_excludes_another_process(self):
        context = multiprocessing.get_context("spawn")
        entered = context.Queue()
        release_first = context.Queue()
        release_second = context.Queue()
        with tempfile.TemporaryDirectory() as root:
            first = context.Process(target=hold_build_lock, args=(root, entered, release_first))
            second = context.Process(target=hold_build_lock, args=(root, entered, release_second))
            first.start()
            self.assertEqual(first.pid, entered.get(timeout=5))
            second.start()
            with self.assertRaises(queue.Empty):
                entered.get(timeout=0.3)
            release_first.put(None)
            self.assertEqual(second.pid, entered.get(timeout=5))
            release_second.put(None)
            first.join(timeout=5)
            second.join(timeout=5)
            self.assertEqual(0, first.exitcode)
            self.assertEqual(0, second.exitcode)


class ClientRegionTests(unittest.TestCase):
    # Identities read from each region's official KRSDK.bin / globalgamemanagers (CDN or installed client).
    REGIONS = {
        "en": ("G143", "A1855", "PGR", "KR_G143/A1855"),
        "tw": ("G279", "A1760", "戰雙帕彌什", "KR_G279/A1760"),
        "kr": ("G286", "A1794", "퍼니싱", "KR_G286/A1794"),
        "jp": ("G282", "A1778", "パニグレ", "KR_G282/A1778"),
    }

    def client(self, root, project, product, name):
        plugins = Path(root, "PGR_Data/Plugins/KRSDKRes")
        plugins.mkdir(parents=True)
        (plugins / "KRSDK.bin").write_text(f"KR_GameVersion=4.8.0\nKR_ProductId={product}\nKR_ProjectId={project}\n", encoding="utf-8")
        raw = name.encode()
        Path(root, "PGR_Data/globalgamemanagers").write_bytes(
            b"\x01" * 9 + b"\x08\x00\x00\x00kurogame" + len(raw).to_bytes(4, "little") + raw + b"\x00" * (-len(raw) % 4) + b"tail"
        )
        return Path(root)

    def test_each_region_is_detected_and_paths_derived(self):
        for region, (project, product, name, cache) in self.REGIONS.items():
            with self.subTest(region=region), tempfile.TemporaryDirectory() as root:
                identity = (project, product, name)
                self.assertEqual((region, identity, "client"), run_steam.resolve_region(self.client(root, *identity), None))
                self.assertEqual(identity, run_steam.REGION_IDENTITIES[region])
                self.assertEqual(run_steam._SIKARUGIR_APPDATA / cache, run_steam.krsdk_cache_dir(identity))
                self.assertEqual(run_steam._SIKARUGIR_LOCALLOW / "kurogame" / name, run_steam.local_low_dir(identity))

    def test_unreadable_client_falls_back_to_table_or_override(self):
        with tempfile.TemporaryDirectory() as root:
            self.assertEqual(("en", run_steam.REGION_IDENTITIES["en"], "table"), run_steam.resolve_region(Path(root), None))
            self.assertEqual(("jp", run_steam.REGION_IDENTITIES["jp"], "table"), run_steam.resolve_region(Path(root), "jp"))

    def test_override_beats_a_mismatching_client(self):
        with tempfile.TemporaryDirectory() as root:
            client = self.client(root, "G279", "A1760", "戰雙帕彌什")
            self.assertEqual(("kr", run_steam.REGION_IDENTITIES["kr"], "table"), run_steam.resolve_region(client, "kr"))


class WineLaunchEnvTests(unittest.TestCase):
    def test_version_override_is_merged_once(self):
        self.assertEqual(run_steam.merge_version_dll_override(""), "version=n,b")
        self.assertEqual(run_steam.merge_version_dll_override("d3d11,dxgi=n,b"), "d3d11,dxgi=n,b;version=n,b")
        self.assertEqual(run_steam.merge_version_dll_override("d3d11,dxgi=n,b;"), "d3d11,dxgi=n,b;version=n,b")
        self.assertEqual(run_steam.merge_version_dll_override("version=n,b"), "version=n,b")
        self.assertEqual(run_steam.merge_version_dll_override("d3d11,version=n"), "d3d11,version=n")

    def test_windows_mongod_on_linux_disables_ftdc(self):
        with patch.object(run_steam.sys, "platform", "linux"):
            command = run_steam.local_mongod_command(r"C:\mongo\mongod.exe", "/data", "127.0.0.1", 27017, "/data/mongod.log")
        self.assertEqual(command[-2:], ["--setParameter", "diagnosticDataCollectionEnabled=false"])
        with patch.object(run_steam.sys, "platform", "win32"):
            native = run_steam.local_mongod_command("mongod.exe", r"C:\data", "127.0.0.1", 27017, r"C:\data\mongod.log")
        self.assertNotIn("--setParameter", native)
        with patch.object(run_steam.sys, "platform", "linux"):
            unix = run_steam.local_mongod_command("/usr/bin/mongod", "/data", "127.0.0.1", 27017, "/data/mongod.log")
        self.assertNotIn("--setParameter", unix)

    def test_probe_tcp_host_normalizes_wildcard_binds(self) -> None:
        self.assertEqual(run_steam.probe_tcp_host("0.0.0.0"), "127.0.0.1")
        self.assertEqual(run_steam.probe_tcp_host("*"), "127.0.0.1")
        self.assertEqual(run_steam.probe_tcp_host("::"), "::1")
        self.assertEqual(run_steam.probe_tcp_host("[::]"), "::1")
        self.assertEqual(run_steam.probe_tcp_host("127.0.0.1"), "127.0.0.1")


if __name__ == "__main__":
    unittest.main()
