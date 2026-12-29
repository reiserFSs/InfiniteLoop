"""Language mod, machine translation: run against stand-ins for the client. Needs Lua 5.3 ($LUA, lua5.3 or texlua) and
PGR_LUA=<PGR_Data>/EN/lua/matrix for the client's own Json module; skipped without them."""
import os
import re
import shutil
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LUA = os.environ.get("LUA") or shutil.which("lua5.3") or shutil.which("texlua")
CLIENT = os.environ.get("PGR_LUA")


class AutoTranslateTests(unittest.TestCase):
    @unittest.skipUnless(LUA and CLIENT, "needs Lua 5.3 and PGR_LUA")
    def test_translates_remembers_and_recovers(self):
        done = subprocess.run([LUA, str(ROOT / "Scripts/auto_translate_test/harness.lua"), str(ROOT / "Mods/language"),
                               str(ROOT / "Mods/core"), CLIENT], capture_output=True, text=True)
        self.assertEqual((0, "ok"), (done.returncode, done.stdout.strip()), done.stdout + done.stderr)

    @unittest.skipUnless(LUA and CLIENT, "needs Lua 5.3 and PGR_LUA")
    def test_screen_works_in_every_language_and_shape(self):
        for language in ("en", "ja", "ko", "zh-CN", "zh-TW"):
            for width in (1440, 1920, 2400):
                done = subprocess.run([LUA, str(ROOT / "Scripts/language_screen_test/harness.lua"), str(ROOT / "Mods/language"),
                                       str(ROOT / "Mods/core"), CLIENT, language, str(width)], capture_output=True, text=True)
                self.assertEqual((0, "ok"), (done.returncode, done.stdout.strip().split("\n")[-1]), done.stderr)

    def test_screen_texts_exist_in_every_language(self):
        folder = ROOT / "Mods/language/XAscNet"
        entries = re.findall(r"^    (\w+) = \{(.*?)\},$", (folder / "XAscNetLanguageText.lua").read_text(encoding="utf-8"), re.S | re.M)
        self.assertGreater(len(entries), 60)
        for key, body in entries:
            found = re.findall(r'(en|ja|ko|\["zh-CN"\]|\["zh-TW"\]) = "((?:[^"\\]|\\.)*)"', body)
            self.assertEqual(["en", "ja", "ko", '["zh-CN"]', '["zh-TW"]'], [lang for lang, _ in found], key)
            self.assertEqual(1, len({tuple(re.findall("%[sd]", value)) for _, value in found}), key)
        engine = (folder / "XAscNetAutoTranslate.lua").read_text(encoding="utf-8")
        screen = (folder / "XAscNetLanguageScreen.lua").read_text(encoding="utf-8")
        used = set(re.findall(r'"((?:need|stopped|say)_\w+|custom_ai)"', engine)) | set(re.findall(r'\btr\("(\w+)"[,)]', screen))
        self.assertEqual(set(), used - {key for key, _ in entries})


if __name__ == "__main__":
    unittest.main()
