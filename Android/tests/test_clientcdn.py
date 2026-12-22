import hashlib
import io
import json
import shlex
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from Android.runtime import clientcdn



class PreloadCompatibilityTests(unittest.TestCase):
    def test_ready_compatible_files_do_not_stop_the_game(self):
        profile = (Path("unused"), {"matrix/test.uab": {"originals": ["a" * 40], "patched": "b" * 40}})
        path = "/sdcard/Android/data/com.kurogame.punishing.grayraven.jp/files/document/"
        profile[1]["launch/index"] = {"originals": ["c" * 40], "patched": "d" * 40}
        reply = f"{'d' * 40}  {path}launch/index\nRish warning\n{'b' * 40}  {path}matrix/test.uab"
        client = Mock(run=Mock(return_value=reply))
        self.assertFalse(clientcdn.apply_preload_compatibility(client, "com.kurogame.punishing.grayraven.jp",
                                                              "c" * 40, profile))
        self.assertNotIn("force-stop", client.run.call_args.args[0])

    def test_foreign_asset_is_rejected_before_stopping_game(self):
        profile = (Path("unused"), {"matrix/test.uab": {"originals": ["a" * 40], "patched": "b" * 40}})
        path = "/sdcard/Android/data/com.kurogame.punishing.grayraven.jp/files/document/matrix/test.uab"
        client = Mock(run=Mock(return_value=f"{'d' * 40}  {path}"))
        with self.assertRaisesRegex(ValueError, "modified by another patch"):
            clientcdn.apply_preload_compatibility(client, "com.kurogame.punishing.grayraven.jp",
                                                  "c" * 40, profile)
        client.run.assert_called_once()


class ClientCdnApplyTests(unittest.TestCase):
    def test_pc_style_file_delta_is_hash_based_and_uses_each_revision(self):
        old = {"a.uab": clientcdn.Row("a.uab", "a" * 40, 10, "100", 0)}
        same = clientcdn.Row("a.uab", "a" * 40, 10, "110", 0)
        missing = clientcdn.Row("b.uab", "b" * 40, 20, "120", 1)
        self.assertEqual([missing], clientcdn.select_files(old, {"a.uab": same, "b.uab": missing}, set()))
        release = "client/patch/original/com.kurogame.punishing.grayraven.jp/4.9.0/android/Release"
        paths = {"120": {"version": "5.0.0", "key": "other"}}
        self.assertEqual("client/patch/other/com.kurogame.punishing.grayraven.jp/5.0.0/android/Release/120/matrix/b.uab",
                         clientcdn.build_path(release, paths, missing, "matrix"))
        with self.assertRaises(ValueError):
            clientcdn.build_path(release, {"120": {"version": "../../", "key": "other"}}, missing, "matrix")

    def test_index_rows_come_from_a_report_not_rish_output(self):
        with tempfile.TemporaryDirectory() as folder:
            index = Path(folder) / "matrix-index"

            def run(command, **kwargs):
                self.assertIn("--index-rows", command)
                Path(shlex.split(command)[-1]).write_text(f"asset.uab\t{'a' * 40}\t12\t120\t0\n",
                                                          encoding="utf-8")
                return "partial\tstdout"

            rows = clientcdn.index_rows(Mock(run=run), "/detector", index)
            self.assertEqual(rows["asset.uab"].build, "120")
            self.assertFalse(index.with_suffix(".rows").exists())

    def test_already_applied_preload_verifies_startup_without_downloading_resources(self):
        sha = "a" * 40
        old = "b" * 40
        commands = []

        def run(command, **kwargs):
            commands.append(command)
            if command.startswith("sha1sum "):
                return sha + " index"
            if "document/launch/index" in command and "cp " in command:
                Path(shlex.split(command.split(";")[1].strip())[-1]).write_bytes(b"installed")
            return ""

        def fetch(hosts, path, bound, **kwargs):
            if path.endswith("/config.tab"):
                return (f"PreloadEnable\tint\t1\nPreloadSvnVersion\tstring\t120\n"
                        f"PreloadSize\tint\t12\nPreloadSha\tstring\t{sha}\n"
                        f"IndexSha1\tstring\t{old}\n").encode()
            if path.endswith("LastBuildVersion.json"):
                return json.dumps({"LeastVersionFile": "120", "LeastLaunchVersion": "121",
                                   "VersionOrder": ["120"], "VersionPath": {}}).encode()
            self.assertTrue(path.endswith("/121/launch/index"))
            return b"official"

        with tempfile.TemporaryDirectory() as folder, \
                patch.object(clientcdn, "SHARE", Path(folder)), \
                patch.object(clientcdn, "fetch", side_effect=fetch) as cdn, \
                patch.object(clientcdn, "verify_ready_launch") as verify:
            clientcdn.apply(Mock(run=run), "/detector", "com.herogame.gplay.punishing.grayraven.jp",
                            "jp", "4.9.0", "120", sha)
        self.assertEqual(cdn.call_count, 3)
        verify.assert_called_once()
        self.assertEqual(verify.call_args.args[3], "121")
        self.assertFalse(any("am force-stop" in command or "--index-rows" in command for command in commands))

    def test_official_cache_is_reused_only_after_matching_hashes(self):
        row = clientcdn.Row("new.uab", hashlib.sha1(b"payload").hexdigest(), 7, "120", 1)
        run = Mock(side_effect=["new.uab", f"{row.sha}  new.uab"])
        with tempfile.TemporaryDirectory() as folder:
            stage = Path(folder)
            self.assertEqual({"new.uab": row.sha}, clientcdn.verified_cache(
                Mock(run=run), stage, "/game/preload/matrix/Cache", [row], replace=False))
            self.assertIn("sha1sum -- new.uab", (stage / "cache-check.sh").read_text())
            reference = Mock(run=Mock(side_effect=["new.uab", ("0" * 40) + "  new.uab"]))
            with self.assertRaisesRegex(ValueError, "conflicting resource"):
                clientcdn.verified_cache(reference, stage, "/game/preload/matrix/Cache", [row], replace=False)

    def test_prepared_preload_rejects_different_base(self):
        live, target, other = "a" * 40, "b" * 40, "c" * 40
        config = (f"PreloadEnable\tint\t1\nPreloadSvnVersion\tstring\t120\n"
                  f"PreloadSize\tint\t16\nPreloadSha\tstring\t{target}\nIndexSha1\tstring\t{live}\n").encode()
        run = Mock(side_effect=["", live + " index", target + " end_index", other + " start_index"])
        with patch.object(clientcdn, "fetch", return_value=config) as fetch:
            with self.assertRaisesRegex(ValueError, "different installed build"):
                clientcdn.apply(Mock(run=run), "/detector", "com.herogame.gplay.punishing.grayraven.jp",
                                "jp", "4.9.0", "120", target)
            self.assertEqual(fetch.call_count, 1)
            self.assertFalse(any("am force-stop" in call.args[0] for call in run.call_args_list))

    def test_reuses_https_connection_across_verified_files(self):
        results = []
        for body in (b"alpha", b"beta"):
            response = io.BytesIO(body)
            response.status = 200
            results.append(response)
        connection = Mock(getresponse=Mock(side_effect=results))
        with (tempfile.TemporaryDirectory() as temporary,
              patch.object(clientcdn, "getproxies", return_value={}),
              patch.object(clientcdn, "HTTPSConnection", return_value=connection) as opened,
              clientcdn.DownloadConnections() as downloads):
            for name, body in (("one", b"alpha"), ("two", b"beta")):
                target = Path(temporary) / name
                clientcdn.fetch(("cdn.example",), name, len(body), destination=target,
                                sha=hashlib.sha1(body).hexdigest(), connections=downloads)
                self.assertEqual(target.read_bytes(), body)
        opened.assert_called_once_with("cdn.example", timeout=18)
        self.assertEqual([call.args for call in connection.request.call_args_list],
                         [("GET", "/prod/one"), ("GET", "/prod/two")])
        connection.close.assert_called_once()

    def test_pooled_requests_do_not_follow_unapproved_or_plain_http_redirect(self):
        for target in ("https://different.example/file", "http://cdn.example/file"):
            redirect = io.BytesIO()
            redirect.status = 302
            redirect.getheader = Mock(return_value=target)
            connection = Mock(getresponse=Mock(return_value=redirect))
            with (patch.object(clientcdn, "getproxies", return_value={}),
                  patch.object(clientcdn, "HTTPSConnection", return_value=connection) as opened,
                  clientcdn.DownloadConnections() as downloads):
                with self.assertRaisesRegex(ValueError, "official HTTPS hosts"):
                    with downloads.open("https://cdn.example/file", ("cdn.example",)):
                        self.fail("Redirect was accepted")
            opened.assert_called_once()

    def test_download_progress_uses_bytes_and_rolls_back_a_failed_source(self):
        with (patch.object(clientcdn.time, "monotonic", side_effect=[0, 1, 3, 6, 6.1]),
              patch.object(clientcdn, "report_progress") as report):
            progress = clientcdn.DownloadProgress(1, 1000)
            progress.update(200)
            progress.update(400)
            self.assertEqual(report.call_args.args, ("download", 0, 1, (600, 1000, 200, 2)))
            progress.update(-100)
            self.assertEqual(report.call_args.args[3][:2], (500, 1000))
            progress.complete()
            self.assertEqual(report.call_args.args[1], 1)

    def test_prerelease_batches_limit_temporary_bytes_without_dropping_large_assets(self):
        rows = [clientcdn.Row(str(index), "a" * 40, size, "120", 1)
                for index, size in enumerate((7, 4, 20, 5, 5))]
        batches = list(clientcdn.download_batches(rows, 10))
        self.assertEqual([["0"], ["1"], ["2"], ["3", "4"]],
                         [[row.name for row in batch] for batch in batches])

    def test_game_indexes_are_written_after_resources_and_never_to_live_document(self):
        original = b"start"
        target = b"target"
        old_sha = hashlib.sha1(original).hexdigest()
        target_sha = hashlib.sha1(target).hexdigest()
        resource = clientcdn.Row("new.uab", hashlib.sha1(b"payload").hexdigest(), 7, "120", 1)
        unchanged = clientcdn.Row("same.uab", "a" * 40, 10, "100", 0)
        install_scripts = []

        def run(script, **kwargs):
            if script.startswith("sha1sum "):
                return old_sha + " index"
            if script.startswith("cp "):
                Path(shlex.split(script)[-1]).write_bytes(original)
            parts = shlex.split(script)
            if len(parts) >= 2 and parts[0] == "sh" and Path(parts[1]).name == "install.sh":
                install_scripts.append(Path(parts[1]).read_text(encoding="utf-8"))
            return ""

        def fetch(hosts, path, bound, *, destination=None, sha=None, progress=None, connections=None):
            if destination:
                destination.write_bytes(b"payload")
                return b""
            if path.endswith("config.tab"):
                return (f"PreloadEnable\tint\t1\nPreloadSvnVersion\tstring\t120\n"
                        f"PreloadSize\tint\t{len(target)}\nPreloadSha\tstring\t{target_sha}\n"
                        f"IndexSha1\tstring\t{old_sha}\n").encode()
            if path.endswith("LastBuildVersion.json"):
                return json.dumps({"LeastVersionFile": "120", "LeastLaunchVersion": "120",
                                   "VersionOrder": ["100", "120"], "VersionPath": {}}).encode()
            return target

        def rows(partner, detector, path):
            return {"same.uab": unchanged} if path.name == "start_index" else {"same.uab": unchanged, "new.uab": resource}

        with tempfile.TemporaryDirectory() as folder, \
                patch.object(clientcdn, "SHARE", Path(folder)), \
                patch.object(clientcdn, "fetch", side_effect=fetch), \
                patch.object(clientcdn, "index_rows", side_effect=rows):
            clientcdn.apply(Mock(run=run), "/detector", "com.herogame.gplay.punishing.grayraven.jp",
                            "jp", "4.9.0", "120", target_sha)

        script, = install_scripts
        self.assertNotIn("/preload/matrix/Cache/same.uab", script)
        self.assertNotIn("/document/matrix/index.cradle-new", script)
        self.assertIn("/download/launch/index_120", script)
        self.assertLess(script.index("/Cache/new.uab"), script.index("/preload/matrix/end_index"))
        self.assertIn("/.cradle-preload/", script)


class ClientCdnAuditTests(unittest.TestCase):
    def test_only_explicit_missing_resource_is_downloaded_and_published(self):
        index = b"installed"
        digest = hashlib.sha1(index).hexdigest()
        sha = hashlib.sha1(b"asset").hexdigest()
        rows = {
            name: clientcdn.Row(name, sha, 5, "120", 1)
            for name in ("one.uab", "two.uab")
        }
        retrieved = []
        scripts = []
        events = []

        def fetch(hosts, path, bound, *, destination=None, sha=None, progress=None, connections=None):
            if destination:
                retrieved.append(destination.name)
                events.append("download")
                destination.write_bytes(b"asset")
                return b""
            if path.endswith("config.tab"):
                return f"LeastVersionFile\tint\t120\nIndexSha1\tstring\t{digest}\n".encode()
            return b'{"LeastVersionFile":120,"VersionOrder":["120"],"VersionPath":{}}'

        def run(command, **kwargs):
            if command.startswith("sha1sum "):
                return digest + " index"
            if command.startswith("set -eu; cp "):
                (next(clientcdn.SHARE.iterdir()) / "index").write_bytes(index)
                return ""
            if "--audit-matrix" in command:
                report = Path(shlex.split(command)[-1])
                report.write_text("".join(f"{name}\t{sha}\t5\t120\t1\n" for name in rows) + "audit\t0\t0",
                                  encoding="utf-8")
                return ""
            if command.startswith("if ! pidof"):
                return "stopped"
            if "am force-stop" in command:
                events.append("close")
                return ""
            if "--publish-missing" in command:
                events.append("publish")
                parts = shlex.split(command)
                scripts.append(parts[2])
                Path(parts[-1]).write_text("restored\n", encoding="utf-8")
                return ""
            return ""

        from contextlib import redirect_stdout
        from io import StringIO

        with tempfile.TemporaryDirectory() as folder, \
                patch.object(clientcdn, "SHARE", Path(folder)), \
                patch.object(clientcdn, "fetch", side_effect=fetch), redirect_stdout(StringIO()) as output:
            args = (Mock(run=run), "/detector", "com.herogame.gplay.punishing.grayraven.jp", "jp", "4.9.0")
            clientcdn.audit(*args, None)
            self.assertFalse(retrieved)
            self.assertIn("CRADLE_AUDIT 2 0 0 10", output.getvalue())
            clientcdn.audit(*args, "0" * 64, "one.uab")
            self.assertFalse(retrieved)
            self.assertIn("CRADLE_AUDIT_PLAN_DIFFERENT", output.getvalue())
            plan = clientcdn.repair_plan(digest, rows)
            clientcdn.audit(*args, plan, "already-modded.uab")
            self.assertFalse(retrieved)
            self.assertIn("CRADLE_AUDIT_FILE_NOT_MISSING", output.getvalue())
            clientcdn.audit(*args, plan, "one.uab", close_game=True)
            self.assertIn("CRADLE_REPAIRED 1", output.getvalue())

        self.assertEqual(["one.uab"], retrieved)
        self.assertEqual(["download", "close", "publish"], events)
        script, = scripts
        self.assertIn("--publish-missing", script)
        self.assertNotIn("two.uab", script)
        self.assertNotIn("am force-stop", script)
