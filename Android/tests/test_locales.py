import re
import unittest
from pathlib import Path

RES = Path(__file__).resolve().parents[1] / 'launcher/app/src/main/res'
LOCALES = ('ja', 'ko', 'zh-rCN', 'zh-rTW')


def strings(folder):
    text = (RES / folder / 'strings.xml').read_text(encoding='utf-8')
    return dict(re.findall(r'<string name="([^"]+)"[^>]*>(.*?)</string>', text, re.S))


class LocaleTest(unittest.TestCase):
    def test_every_language_has_every_string(self):
        base = strings('values')
        for locale in LOCALES:
            translated = strings(f'values-{locale}')
            self.assertEqual([], sorted(set(base) - set(translated)), f'values-{locale} is missing strings')
            self.assertEqual([], sorted(set(translated) - set(base)), f'values-{locale} has strings the app does not have')

    def test_translations_keep_the_format_arguments(self):
        base = strings('values')
        for locale in LOCALES:
            for name, value in strings(f'values-{locale}').items():
                if name not in base:
                    continue
                self.assertEqual(sorted(re.findall(r'%\d*\$?[sd]', base[name])),
                                 sorted(re.findall(r'%\d*\$?[sd]', value)), f'{locale}:{name}')

    def test_setup_steps_keep_short_english_text(self):
        # The wizard's button labels and the line under them must fit a phone screen without wrapping into a paragraph.
        base = strings('values')
        steps = {name: value for name, value in base.items() if name.startswith('step_')}
        self.assertIn('step_play', steps)
        for name, value in steps.items():
            limit = 80 if name.endswith('_hint') else 40
            self.assertTrue(0 < len(value) <= limit, f'{name}: {value}')


if __name__ == '__main__':
    unittest.main()
