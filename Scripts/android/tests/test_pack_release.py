import os
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path


class ReleasePackagingTest(unittest.TestCase):
    def test_android_release_version_is_incremented(self):
        gradle = (Path(__file__).resolve().parents[1] / 'launcher/app/build.gradle.kts').read_text(encoding='utf-8')
        self.assertIn('versionCode = 4', gradle)
        self.assertIn('versionName = "0.4.0"', gradle)

    def test_runtime_cache_is_excluded_from_archive_and_manifest(self):
        script = Path(__file__).resolve().parents[1] / 'pack.ps1'
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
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


if __name__ == '__main__':
    unittest.main()
