"""Run the actual client compiler against both Excel catalogs and altered copies."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from localization import ROOT, TOOL, generate_keys


def run(*args, ok=True):
    result = subprocess.run(['dotnet', TOOL / 'bin/Debug/net10.0/AiNative.Config.Tool.dll', *args],
                            cwd=ROOT, capture_output=True, encoding='utf-8')
    if (result.returncode == 0) != ok:
        raise AssertionError(result)
    return json.loads(result.stdout)


class LocalizationTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.source = self.root / 'Localization'
        shutil.copytree(ROOT / 'examples/config/GridGame/Localization', self.source)

    def edit(self, field, value):
        args = ['export', '--root', self.source, '--table', 'Strings', '--key', '["Turn"]',
                '--field', field, '--value', json.dumps(value)]
        preview = run(*args)
        run(*args, '--apply', '--expected', preview['sourceHash'])

    def test_examples_have_complete_languages_and_matching_code(self):
        for game in ('GridGame', 'PhysicsSandbox'):
            source = ROOT / 'examples/config' / game / 'Localization'
            output = self.root / game
            report = run('localize', '--root', source, '--out', output, '--strict')
            self.assertEqual([], report['missing'])
            self.assertEqual([], report['warnings'])
            doc = json.loads((output / 'Localization.json').read_bytes())
            self.assertEqual(['zh-CN', 'en'], doc['Languages'])
            keys = ROOT / 'examples/unity' / game / 'Assets/Play/TextKeys.g.cs'
            self.assertEqual(keys.read_text(encoding='utf-8'), generate_keys(output).decode())
            values = {row['Key']: row['Values'] for row in doc['Rows']}
            self.assertEqual(['简体中文', 'English'], values['LanguageName'])
            self.assertEqual(['单机游戏', 'Single player'], values['Single'])

    def test_missing_translation_warns_or_blocks_strict_publication(self):
        self.edit('en', None)
        report = run('localize', '--root', self.source)
        self.assertEqual(['Turn/en'], report['missing'])
        self.assertIn('Strings.xlsx/Strings!C', report['warnings'][0])
        output = self.root / 'bad'
        error = run('localize', '--root', self.source, '--out', output, '--strict', ok=False)
        self.assertEqual('MissingTranslation', error['code'])
        self.assertFalse(output.exists())

    def test_placeholder_mismatch_points_at_the_excel_cell(self):
        self.edit('en', 'Turn {0}')
        error = run('localize', '--root', self.source, ok=False)
        self.assertEqual('InvalidTranslation', error['code'])
        self.assertRegex(error['path'], r'Strings\.xlsx/Strings!C\d+$')

    def test_reordered_arguments_and_changed_words_do_not_change_keys(self):
        self.edit('en', 'Round {1} · {0}')
        run('localize', '--root', self.source, '--strict', '--out', self.root / 'new')
        doc = json.loads((self.root / 'new/Localization.json').read_bytes())
        self.assertEqual('Round {1} · {0}', next(r for r in doc['Rows'] if r['Key'] == 'Turn')['Values'][1])
        expected = ROOT / 'examples/unity/GridGame/Assets/Play/TextKeys.g.cs'
        self.assertEqual(expected.read_text(encoding='utf-8'), generate_keys(self.root / 'new').decode())

    def test_changing_both_languages_changes_the_compiled_signature(self):
        self.edit('en', 'Turn {0}')
        self.edit('zh_CN', '回合 {0}')
        output = self.root / 'changed'
        run('localize', '--root', self.source, '--strict', '--out', output)
        self.assertIn('Turn(GameLanguage language, object? arg0)', generate_keys(output).decode())
        keys = ROOT / 'examples/unity/GridGame/Assets/Play/TextKeys.g.cs'
        self.assertIn('Turn(GameLanguage language, object? arg0, object? arg1)', keys.read_text(encoding='utf-8'))

    def test_client_tables_are_excluded_from_server_build(self):
        output = self.root / 'server'
        run('build', '--root', self.source, '--target', 'server', '--out', output)
        self.assertEqual(['manifest.json'], [p.name for p in output.iterdir()])
        run('localize', '--root', self.source, '--target', 'server', ok=False)


if __name__ == '__main__':
    unittest.main()
