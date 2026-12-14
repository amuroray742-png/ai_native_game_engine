"""Exercise the actual Excel compiler and compile its generated C# for both games."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / 'src/AiNative.Input.Tool/bin/Debug/net10.0/AiNative.Input.Tool.dll'
CONFIG = ROOT / 'src/AiNative.Config.Tool/bin/Debug/net10.0/AiNative.Config.Tool.dll'


def run(tool, *args, ok=True):
    result = subprocess.run(['dotnet', tool, *args], capture_output=True, encoding='utf-8', cwd=ROOT)
    if (result.returncode == 0) != ok:
        raise AssertionError(result)
    return json.loads(result.stdout)


class InputConfigTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.source = self.folder / 'Input'
        shutil.copytree(ROOT / 'examples/config/PhysicsSandbox/Input', self.source)

    def test_two_games_compile_against_core(self):
        for game in ['GridGame', 'PhysicsSandbox']:
            out = self.folder / game
            source = ROOT / 'examples/config' / game / 'Input'
            result = run(TOOL, source, out)
            document = json.loads((out / 'Input.json').read_bytes())
            self.assertEqual(result['version'], document['Version'])
            self.assertEqual(document['Actions'], json.loads((out / 'actions.json').read_bytes()))
            tracked = ROOT / 'examples/unity' / game / 'Assets/Play/GameActions.g.cs'
            self.assertEqual(tracked.read_text(encoding='utf-8'), (out / tracked.name).read_text(encoding='utf-8'))
            project = out / 'Example.csproj'
            library = ROOT / 'src/AiNative.Input/bin/Debug/netstandard2.1/AiNative.Input.dll'
            project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                               '<TargetFramework>netstandard2.1</TargetFramework><LangVersion>9.0</LangVersion>'
                               '<TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>'
                               f'<ItemGroup><Reference Include="AiNative.Input"><HintPath>{library}</HintPath>'
                               '</Reference></ItemGroup></Project>', encoding='utf-8')
            subprocess.run(['dotnet', 'build', project, '--nologo'], cwd=ROOT, check=True)

    def set_key(self, key):
        args = ['export', '--root', self.source, '--table', 'Bindings', '--key', '["jump.key"]',
                '--field', 'control', '--value', json.dumps(key)]
        preview = run(CONFIG, *args)
        run(CONFIG, *args, '--apply', '--expected', preview['sourceHash'])

    def test_change_only_rebuilds_runtime_and_reports_conflicting_cell(self):
        before, after = self.folder / 'a', self.folder / 'b'
        run(TOOL, self.source, before)
        self.set_key('J')
        run(TOOL, self.source, after)
        self.assertEqual((before / 'GameActions.g.cs').read_bytes(), (after / 'GameActions.g.cs').read_bytes())
        self.assertNotEqual((before / 'Input.json').read_bytes(), (after / 'Input.json').read_bytes())
        self.set_key('InvalidButton')
        report = run(TOOL, self.source, self.folder / 'rejected', ok=False)
        self.assertRegex(report['path'], r'Input.xlsx/Bindings!D[0-9]+')
        self.assertFalse((self.folder / 'rejected').exists())

    def changes(self, *pairs):
        path = self.folder / 'edits.json'
        path.write_text(json.dumps(dict(changes=[dict(bindingId=key, control=control)
                                                 for key, control in pairs])))
        return path

    def test_batch_swap_preview_apply_and_rebuild(self):
        files = {path: path.read_bytes() for path in self.source.iterdir()}
        request = self.changes(('move.left', 'D'), ('move.right', 'A'))
        preview = self.folder / 'preview'
        run(TOOL, self.source, preview, '--changes', request)
        plan = json.loads((preview / 'plan.json').read_bytes())
        self.assertEqual([('A', 'D'), ('D', 'A')], [(c['previous'], c['control']) for c in plan['changes']])
        self.assertEqual(files, {path: path.read_bytes() for path in self.source.iterdir()})
        result = run(TOOL, self.source, self.folder / 'confirmed', '--changes', request, '--apply', plan['token'])
        self.assertTrue(result['applied'])
        rebuilt = self.folder / 'rebuilt'
        run(TOOL, self.source, rebuilt)
        self.assertEqual((preview / 'Input.json').read_bytes(), (rebuilt / 'Input.json').read_bytes())
        self.assertEqual(['Input.xlsx'], [p.name for p, data in files.items() if p.read_bytes() != data])
        self.assertEqual(set(files), set(self.source.iterdir()))

    def test_failed_publication_restores_the_entire_workbook(self):
        book = self.source / 'Input.xlsx'
        original = book.read_bytes()
        request = self.changes(('jump.key', '<Keyboard>/digit1'))
        preview = self.folder / 'preview'
        run(TOOL, self.source, preview, '--changes', request)
        token = json.loads((preview / 'plan.json').read_bytes())['token']
        occupied = self.folder / 'file'
        occupied.write_bytes(b'in use')
        run(TOOL, self.source, occupied, '--changes', request, '--apply', token, ok=False)
        self.assertEqual(original, book.read_bytes())
        self.assertEqual(b'in use', occupied.read_bytes())
        self.assertEqual(3, len(list(self.source.iterdir())))

    def test_no_partial_update_on_conflict_or_stale_diff(self):
        book = self.source / 'Input.xlsx'
        original = book.read_bytes()
        fail = self.folder / 'rejected'
        for invalid in [(('move.left', 'D'),), (('jump.key', 'J'), ('jump.key', 'K')),
                        (('jump.key', 'J'), ('unknown', 'K')), (('jump.touch', 'J'),)]:
            run(TOOL, self.source, fail, '--changes', self.changes(*invalid), ok=False)
            self.assertEqual(original, book.read_bytes())
        preview = self.folder / 'preview'
        request = self.changes(('jump.key', 'J'))
        run(TOOL, self.source, preview, '--changes', request)
        token = json.loads((preview / 'plan.json').read_bytes())['token']
        self.changes(('jump.key', 'K'))
        run(TOOL, self.source, fail, '--changes', request, '--apply', token, ok=False)
        self.assertEqual(original, book.read_bytes())
        self.changes(('jump.key', 'J'))
        self.set_key('L')
        changed = book.read_bytes()
        report = run(TOOL, self.source, fail, '--changes', request, '--apply', token, ok=False)
        self.assertIn('SourceChanged', report['message'])
        self.assertEqual(changed, book.read_bytes())
        self.assertFalse(fail.exists())

    def test_duplicate_symbol_reports_source(self):
        path = self.source / 'actions.json'
        actions = json.loads(path.read_bytes())
        actions[1]['symbol'] = actions[0]['symbol']
        path.write_text(json.dumps(actions))
        report = run(TOOL, self.source, self.folder / 'invalid', ok=False)
        self.assertTrue(report['path'].endswith('.symbol'))


if __name__ == '__main__':
    unittest.main()
