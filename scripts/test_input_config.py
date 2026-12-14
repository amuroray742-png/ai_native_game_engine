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
            if game == 'PhysicsSandbox':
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

    def test_duplicate_symbol_reports_source(self):
        path = self.source / 'actions.json'
        actions = json.loads(path.read_bytes())
        actions[1]['symbol'] = actions[0]['symbol']
        path.write_text(json.dumps(actions))
        report = run(TOOL, self.source, self.folder / 'invalid', ok=False)
        self.assertTrue(report['path'].endswith('.symbol'))


if __name__ == '__main__':
    unittest.main()
