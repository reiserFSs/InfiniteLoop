import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

from setup_snippets import POLL_PORTS_BY_LISTENING, diagnostics


class MongoCredentialRecoveryTests(unittest.TestCase):
    def run_database(self, root, fail_bootstrap=False, crash_bootstrap=False):
        setup = (Path(__file__).parents[1] / 'setup.sh').read_text()
        function = "\n".join(re.search(r'(?ms)^' + name + r'\(\) \{\n.*?^\}', setup).group()
                             for name in ('start_database', 'wait_listening', 'nap'))
        env = os.environ | {'FAIL_BOOTSTRAP': '1' if fail_bootstrap else '0',
                            'CRASH_BOOTSTRAP': '1' if crash_bootstrap else '0'}
        script = f'''set -e
app={str(root / 'app')!r}
base={str(root / 'base')!r}
control={str(root / 'control')!r}
logs={str(root / 'logs')!r}
{diagnostics(setup)}
phase() {{ :; }}
die() {{ exit 44; }}
listening() {{ return 0; }}
{POLL_PORTS_BY_LISTENING}process_alive() {{ kill -0 "$1" 2>/dev/null; }}
wait_until_stopped() {{ wait "$1" 2>/dev/null || true; }}
service_exited() {{ exit 45; }}
trap '[[ -z ${{db_pid:-}} ]] || kill "$db_pid" 2>/dev/null || true' EXIT
{function}
start_database
'''
        return subprocess.run(['bash', '-c', script], env=env, capture_output=True, text=True)

    def prepare(self, root):
        for name in ('app/mongo/usr/bin', 'app/.venv/bin', 'base/db', 'control', 'logs'):
            (root / name).mkdir(parents=True)
        mongod = root / 'app/mongo/usr/bin/mongod'
        mongod.write_text('#!/bin/sh\ntrap "exit 0" TERM\nwhile :; do sleep .1; done\n')
        mongod.chmod(0o755)
        python = root / 'app/.venv/bin/python'
        python.write_text('#!/bin/sh\nsleep .2\n[ "$FAIL_BOOTSTRAP" = 0 ] || exit 1\n[ "$CRASH_BOOTSTRAP" = 0 ] || kill -KILL "$4"\nexit 0\n')
        python.chmod(0o755)
        (root / 'base/db/existing').write_text('original data')
        (root / 'control/db-initialized').write_text('ready\n')

    def test_invalid_credential_recovers_without_replacing_data(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.prepare(root)
            (root / 'control/db-password').write_text('bad-credential\n')
            (root / 'control/.db-password-invalid.previous').write_text('previous\n')
            result = self.run_database(root)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertRegex((root / 'control/db-password').read_text(), r'\A[0-9a-f]{64}\Z')
            self.assertEqual('ready\n', (root / 'control/db-initialized').read_text())
            self.assertEqual('original data', (root / 'base/db/existing').read_text())
            saved = list((root / 'control').glob('.db-password-invalid.*'))
            self.assertEqual(2, len(saved))
            self.assertEqual({'previous\n', 'bad-credential\n'}, {path.read_text() for path in saved})

    def test_interrupted_bootstrap_reuses_generated_credential(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.prepare(root)
            (root / 'control/db-password').write_text('bad-credential\n')
            result = self.run_database(root, fail_bootstrap=True)
            self.assertEqual(44, result.returncode)
            credential = (root / 'control/db-password').read_text()
            self.assertRegex(credential, r'\A[0-9a-f]{64}\Z')
            self.assertFalse((root / 'control/db-initialized').exists())
            self.assertEqual('original data', (root / 'base/db/existing').read_text())
            saved = list((root / 'control').glob('.db-password-invalid.*'))
            self.assertEqual(['bad-credential\n'], [path.read_text() for path in saved])
            result = self.run_database(root)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(credential, (root / 'control/db-password').read_text())
            self.assertEqual('ready\n', (root / 'control/db-initialized').read_text())
            self.assertEqual('original data', (root / 'base/db/existing').read_text())

    def test_abnormal_bootstrap_shutdown_does_not_mark_database_ready(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.prepare(root)
            (root / 'control/db-initialized').unlink()
            (root / 'control/db-password').write_text('a' * 64)
            result = self.run_database(root, crash_bootstrap=True)
            self.assertEqual(44, result.returncode, result.stderr)
            self.assertFalse((root / 'control/db-initialized').exists())
            self.assertEqual('a' * 64, (root / 'control/db-password').read_text())
            self.assertEqual('original data', (root / 'base/db/existing').read_text())
            result = self.run_database(root)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual('a' * 64, (root / 'control/db-password').read_text())
            self.assertEqual('ready\n', (root / 'control/db-initialized').read_text())
            self.assertEqual('original data', (root / 'base/db/existing').read_text())

    def test_valid_credential_is_not_changed(self):
        for suffix in ('', '\n', '\n\n\n'):
            with self.subTest(suffix=repr(suffix)), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                self.prepare(root)
                original = 'a' * 64 + suffix
                (root / 'control/db-password').write_text(original)
                result = self.run_database(root)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(original, (root / 'control/db-password').read_text())

    def test_nul_byte_is_preserved_and_triggers_recovery(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.prepare(root)
            broken = b'a' * 32 + b'\0' + b'a' * 32
            (root / 'control/db-password').write_bytes(broken)
            result = self.run_database(root)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertRegex((root / 'control/db-password').read_text(), r'\A[0-9a-f]{64}\Z')
            saved = list((root / 'control').glob('.db-password-invalid.*'))
            self.assertEqual([broken], [path.read_bytes() for path in saved])
            self.assertEqual('original data', (root / 'base/db/existing').read_text())


if __name__ == '__main__':
    unittest.main()
