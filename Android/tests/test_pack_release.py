import os
import re
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path


class ReleasePackagingTest(unittest.TestCase):
    def test_android_release_version_is_incremented(self):
        root = Path(__file__).resolve().parents[2]
        path = 'Android/launcher/app/build.gradle.kts'
        gradle = (root / path).read_text(encoding='utf-8')
        version_pattern = r'(?:[A-Za-z]{1,16})?\d{1,6}(?:\.\d{1,6}){0,3}(?:-\d{1,6}|-[A-Za-z]{1,16}(?:[.-]?\d{1,6})?)?'
        name = re.search(rf'(?m)^\s*versionName = "({version_pattern})"$', gradle).group(1)
        code_pattern = r'(?m)^\s*versionCode = (\d+)$'
        code = int(re.search(code_pattern, gradle).group(1))
        self.assertGreater(code, 0)

        def git(*args):
            return subprocess.check_output(['git', *args], cwd=root, text=True).strip()

        def version(value):
            match = re.fullmatch(r'([A-Za-z]{1,16})?(\d{1,6}(?:\.\d{1,6}){0,3})(?:-(\d{1,6})|-([A-Za-z]{1,16})(?:[.-]?(\d{1,6}))?)?', value)
            prefix, base, revision, suffix, sequence = match.groups()
            parts = tuple(map(int, (base + ('.' + revision if revision else '')).split('.')))
            label = suffix or prefix
            return parts + (0,) * (5 - len(parts)) + (not bool(label), (label or '').lower(), int(sequence or 0))

        tags = git('tag', '--merged', 'HEAD', '--list', 'android-v*').splitlines()
        releases = [tag for tag in tags if re.fullmatch('android-v' + version_pattern, tag)]
        if releases:
            tag = max(releases, key=lambda item: version(item[len('android-v'):]))
            previous_name = tag[len('android-v'):]
            previous_path = git('ls-tree', '-r', '--name-only', tag, '--', path, 'Scripts/android/launcher/app/build.gradle.kts')
            previous = git('show', f'{tag}:{previous_path}')
            previous_code = int(re.search(code_pattern, previous).group(1))
            if name == previous_name:
                self.assertEqual(code, previous_code)
            else:
                self.assertGreater(version(name), version(previous_name))
                self.assertGreater(code, previous_code)

    def test_runtime_cache_is_excluded_from_archive_and_manifest(self):
        script = Path(__file__).resolve().parents[1] / 'pack.ps1'
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(os.path.realpath(temporary))
            source = root / 'source'
            package = root / 'package'
            for name in ('modctl.py', 'wheels/example.whl', 'nested/keep.py',
                         '__pycache__/modctl.cpython-312.pyc', 'nested/__pycache__/junk',
                         'nested/old.pyc', 'nested/old.pyo'):
                path = source / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b'fixture')
            package.mkdir()
            env = os.environ.copy()
            env.update(TEST_PACK_SCRIPT=str(script), TEST_RUNTIME=str(source), TEST_PACKAGE=str(package))
            command = r'''
                $ErrorActionPreference = 'Stop'
                $tokens = $null; $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($env:TEST_PACK_SCRIPT, [ref]$tokens, [ref]$errors)
                $calls = $ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Copy-Runtime' }, $true)
                if (-not $calls) { throw 'Runtime packaging does not use Copy-Runtime' }
                function Copy-Runtime($source, $destination) { Copy-Item -LiteralPath $source -Destination $destination -Recurse }
                foreach ($name in 'Copy-Runtime', 'Write-Manifest') {
                    $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
                    if ($function) { Invoke-Expression $function.Extent.Text }
                }
                $out = ''; $stage = ''
                Copy-Runtime $env:TEST_RUNTIME (Join-Path $env:TEST_PACKAGE 'runtime')
                Write-Manifest $env:TEST_PACKAGE (Join-Path $env:TEST_PACKAGE 'SHA256SUMS')
                Compress-Archive -Path (Join-Path $env:TEST_PACKAGE '*') -DestinationPath (Join-Path $env:TEST_PACKAGE 'test.zip')
            '''
            result = subprocess.run(['pwsh', '-NoProfile', '-Command', command], env=env,
                                    capture_output=True, text=True, encoding='utf-8', errors='replace')
            self.assertEqual(result.returncode, 0, result.stderr)
            manifest = (package / 'SHA256SUMS').read_text(encoding='utf-8')
            with zipfile.ZipFile(package / 'test.zip') as archive:
                names = set(archive.namelist())
            for name in ('runtime/modctl.py', 'runtime/wheels/example.whl', 'runtime/nested/keep.py'):
                self.assertIn(name, names)
                self.assertIn(name, manifest)
            for name in names:
                self.assertNotIn('__pycache__', name)
                self.assertFalse(name.endswith(('.pyc', '.pyo')), name)
            self.assertNotIn('__pycache__', manifest)
            self.assertNotIn('.pyc', manifest)
            self.assertNotIn('.pyo', manifest)

    def test_prebuilt_binaries_are_built_or_fetched_not_committed(self):
        android = Path(__file__).resolve().parents[1]
        pack = (android / 'pack.ps1').read_text(encoding='utf-8')
        workflow = (android.parent / '.github/workflows/android-release.yml').read_text(encoding='utf-8')
        pins = (android / 'runtime/requirements.txt').read_text(encoding='utf-8')
        self.assertIn('UnityPy==1.25.2', pins)
        self.assertNotIn('--hash', pins, 'hashes are generated from the bundled wheels, never written by hand')
        self.assertNotIn('@UNITYPY_SHA256@', pack)
        for step in ("'wheelhouse.py'), 'verify'", "'debbundle.py'), 'check'"):
            self.assertIn(step, pack)
        self.assertIn('6e273ab0e991c4e79bc8b1bbb9b9dd739ccac1a8712a541a214078886b7b790f', pack)
        self.assertIn('1953c1fd9708904f8fc1f67774843b4cc3d03e5f2a578ff4d654d0625456bc28', pack)
        for text in ('runs-on: ubuntu-24.04-arm', 'Android/ci/build-runtime.sh', 'name: android-runtime'):
            self.assertIn(text, workflow)
        runtime = (android / 'ci/build-runtime.sh').read_text(encoding='utf-8')
        for text in ('aarch64-unknown-linux-musl', 'wheelhouse.py native', 'debbundle.py build', 'docker run --rm --network none'):
            self.assertIn(text, runtime)
        tracked = subprocess.run(['git', 'ls-files', 'Android/runtime'], cwd=android.parent,
                                 capture_output=True, text=True, encoding='utf-8').stdout
        for name in ('moddetect-aarch64', 'ascnet-p2p-aarch64', 'rish_shizuku.dex', '.whl', 'runtime/debs', 'requirements.lock'):
            self.assertNotIn(name, tracked)

    def test_missing_signing_configuration_fails_before_build(self):
        script = Path(__file__).resolve().parents[1] / 'pack.ps1'
        env = os.environ.copy()
        for name in ('ASCNET_KEYSTORE', 'ASCNET_KEYSTORE_PASSWORD',
                     'ASCNET_KEY_ALIAS', 'ASCNET_KEY_PASSWORD'):
            env.pop(name, None)
        with tempfile.TemporaryDirectory() as output:
            result = subprocess.run(
                ['pwsh', '-NoProfile', '-File', str(script), '-OutputDirectory', output],
                capture_output=True, text=True, env=env, timeout=30,
            )
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Release signing configuration', result.stderr)

    def test_nonexistent_keystore_fails_before_build(self):
        script = Path(__file__).resolve().parents[1] / 'pack.ps1'
        with tempfile.TemporaryDirectory() as output:
            env = os.environ.copy()
            env.update(ASCNET_KEYSTORE=str(Path(output) / 'missing.jks'),
                       ASCNET_KEYSTORE_PASSWORD='unused', ASCNET_KEY_ALIAS='unused',
                       ASCNET_KEY_PASSWORD='unused')
            result = subprocess.run(
                ['pwsh', '-NoProfile', '-File', str(script), '-OutputDirectory', output],
                capture_output=True, text=True, encoding='utf-8', errors='replace',
                env=env, timeout=30,
            )
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('keystore file not found', result.stderr)

    def test_split_archives_split_the_runtime_from_the_server_and_id_follows_the_content(self):
        script = Path(__file__).resolve().parents[1] / 'pack.ps1'
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(os.path.realpath(temporary))
            package = root / 'package'
            files = {'setup.sh': b'setup', 'server-arm64.tar.gz': b'server', 'runtime/modctl.py': b'modctl', 'runtime/outbound_proxy.py': b'proxy',
                     'runtime/debs/Packages': b'packages', 'runtime/debs/a.deb': b'deb',
                     'runtime/wheels/one.whl': b'wheel', 'runtime/requirements.lock': b'lock', 'SHA256SUMS': b'sums',
                     'Infinite-Loop.apk': b'apk'}
            for name, body in files.items():
                path = package / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(body)
            env = os.environ.copy()
            env.update(TEST_PACK_SCRIPT=str(script), TEST_PACKAGE=str(package), TEST_ROOT=str(root))
            command = r"""
                $ErrorActionPreference = 'Stop'
                $tokens = $null; $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($env:TEST_PACK_SCRIPT, [ref]$tokens, [ref]$errors)
                $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'New-SplitArchives' }, $true)
                if (-not $function) { throw 'pack.ps1 has no New-SplitArchives' }
                Invoke-Expression $function.Extent.Text
                $first = New-Item -ItemType Directory (Join-Path $env:TEST_ROOT 'first')
                $second = New-Item -ItemType Directory (Join-Path $env:TEST_ROOT 'second')
                $one = New-SplitArchives $env:TEST_PACKAGE $first.FullName
                # Same content, later timestamps: the archives differ, the id does not.
                foreach ($file in Get-ChildItem -LiteralPath $env:TEST_PACKAGE -Recurse -File) { $file.LastWriteTime = [datetime]'2031-01-01' }
                $two = New-SplitArchives $env:TEST_PACKAGE $second.FullName
                if ($one.Id -ne $two.Id) { throw 'The runtime id changed with timestamps only' }
                [IO.File]::WriteAllBytes((Join-Path $env:TEST_PACKAGE 'runtime/wheels/one.whl'), [byte[]](1, 2, 3))
                $third = New-SplitArchives $env:TEST_PACKAGE (New-Item -ItemType Directory (Join-Path $env:TEST_ROOT 'third')).FullName
                if ($third.Id -eq $one.Id) { throw 'The runtime id did not change with a wheel' }
                [IO.File]::WriteAllBytes((Join-Path $env:TEST_PACKAGE 'server-arm64.tar.gz'), [byte[]](9, 9))
                $fourth = New-SplitArchives $env:TEST_PACKAGE (New-Item -ItemType Directory (Join-Path $env:TEST_ROOT 'fourth')).FullName
                if ($fourth.Id -ne $third.Id) { throw 'The runtime id changed with the server payload' }
            """
            result = subprocess.run(['pwsh', '-NoProfile', '-Command', command], env=env,
                                    capture_output=True, text=True, encoding='utf-8', errors='replace')
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            with zipfile.ZipFile(root / 'first' / 'Infinite-Loop-Server.zip') as archive:
                server = set(archive.namelist())
            with zipfile.ZipFile(root / 'first' / 'Infinite-Loop-Setup.zip') as archive:
                setup = set(archive.namelist())
            with zipfile.ZipFile(root / 'first' / 'Infinite-Loop-Runtime.zip') as archive:
                runtime = set(archive.namelist())
            # The phone already has the app: it is not downloaded again with every server update.
            self.assertEqual({'setup.sh', 'server-arm64.tar.gz', 'runtime/modctl.py', 'runtime/outbound_proxy.py'}, server)
            self.assertEqual({'setup.sh', 'runtime/modctl.py', 'runtime/outbound_proxy.py'}, setup)
            self.assertEqual({'runtime/debs/Packages', 'runtime/debs/a.deb', 'runtime/wheels/one.whl', 'runtime/requirements.lock'}, runtime)
            identifier = (root / 'first' / 'Infinite-Loop-Runtime.id').read_text(encoding='utf-8')
            self.assertRegex(identifier, r'^[0-9a-f]{64}\n$')


if __name__ == '__main__':
    unittest.main()
