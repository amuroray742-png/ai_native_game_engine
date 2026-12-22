"""Exercise the real compiler, Excel cells, generated APIs and version boundaries."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import zipfile
from xml.etree import ElementTree as ET

from game_config import ENGINE, GRID, TOOL, retire_groups
from game_files import Changes

DLL = TOOL / "bin/Debug/net10.0/AiNative.Config.Tool.dll"


class ConfigTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        subprocess.run(["dotnet", "build", TOOL, "-p:RestoreLockedMode=true"], cwd=ENGINE, check=True)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name).resolve()
        self.source = self.folder / "Config"
        shutil.copytree(ENGINE / "examples/config/GridGame", self.source)

    def command(self, *args, fail=None):
        result = subprocess.run(["dotnet", DLL, *args, "--root", self.source], cwd=self.folder,
                                capture_output=True, text=True, encoding="utf-8")
        self.assertEqual(result.returncode, int(bool(fail)), result)
        data = json.loads(result.stdout)
        if fail:
            self.assertEqual(data["code"], fail, data)
        return data

    def test_projections_and_checked_in_source(self):
        self.command("build", "--out", "client", "--code", "Game.g.cs")
        self.command("build", "--out", "server", "--target", "server", "--code", "Server.g.cs")
        self.assertEqual((self.folder/"Game.g.cs").read_bytes(), (GRID/"Assets/Play/GridTables.g.cs").read_bytes())
        for name, hidden, visible in (("client", "auditTag", "boardArt"), ("server", "boardArt", "auditTag")):
            level = json.loads((self.folder/name/"Battle.json").read_bytes())["Levels"][0]
            self.assertIn(visible, level)
            self.assertNotIn(hidden, level)
        self.assertEqual(self.command("diff", "--out", "client")["changes"], [])
        schema = json.loads((self.source/"schema.json").read_bytes())
        schema["tables"][0].update(file="rules.json", sheet="")
        (self.source/"schema.json").write_text(json.dumps(schema))
        (self.source/"rules.json").write_text(json.dumps([dict(id="standard", attackDamage=2, actionPointsPerTurn=2),
                                                         dict(id="fast", attackDamage=3, actionPointsPerTurn=2)]))
        self.command("build", "--out", "json")
        for name in ("manifest", "Common", "Battle"):
            self.assertEqual((self.folder/f"client/{name}.json").read_bytes(), (self.folder/f"json/{name}.json").read_bytes())

    def test_bad_reference_and_header(self):
        levels = self.source / "levels.json"
        levels.write_text(levels.read_text().replace('"fast"', '"missing"'))
        self.assertIn("rulesId", self.command("validate", fail="MissingReference")["path"])
        self.modify("B3", lambda cell, ns: setattr(cell.find(".//" + ns + "t"), "text", "long"))
        self.assertTrue(self.command("validate", fail="HeaderMismatch")["path"].endswith("B3"))

    def modify(self, address, change):
        target = self.source / "Balance.xlsx"
        ns = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"
        with zipfile.ZipFile(target) as original, zipfile.ZipFile(self.folder/"temp.xlsx", "w") as output:
            for name in original.namelist():
                data = original.read(name)
                if 'worksheets/' in name:
                    root = ET.fromstring(data)
                    change(root.find(f".//{ns}c[@r='{address}']"), ns)
                    data = ET.tostring(root)
                output.writestr(name, data)
        (self.folder/"temp.xlsx").replace(target)

    def test_formula_not_cached(self):
        self.modify("B7", lambda cell, ns: cell.insert(0, ET.Element(ns+"f")))
        self.assertIn("B7", self.command("validate", fail="FormulaOrError")["path"])

    def test_temporary_patch_and_explicit_write(self):
        args = ["--table", "Rules", "--key", '["standard"]', "--field", "attackDamage", "--value", "8"]
        report = self.command("patch", *args, "--out", "trial")
        self.assertEqual(self.command("get", *args)["attackDamage"], 2)
        self.command("export", *args, "--apply", "--expected", report["sourceHash"])
        self.assertEqual(self.command("get", *args)["attackDamage"], 8)
        self.command("export", *args, "--apply", "--expected", report["sourceHash"], fail="SourceChanged")
        self.command("template", "--out", "new")
        self.assertTrue((self.folder / "new/Balance.xlsx").exists())

    def test_output_ownership(self):
        dest = self.folder / "Packages"
        dest.mkdir()
        (dest/"manifest.json").write_text("{}")
        (dest/"custom").write_text("keep")
        self.command("build", "--out", "Packages", fail="IOException")
        self.assertEqual((dest/"custom").read_text(), "keep")
        self.command("build", "--out", "original")
        old = self.folder/"original"
        before = (old/"Common.json").read_bytes()
        (old/"Common.json.meta").write_text("meta")
        changes = Changes(self.folder)
        retire_groups(changes, old, dest)
        with self.assertRaises(OSError):
            changes.apply(after_write=lambda: (_ for _ in ()).throw(OSError()))
        self.assertEqual((old/"Common.json").read_bytes(), before)
        changes.apply()
        self.assertFalse((old/"Common.json.meta").exists())
        self.assertFalse((old/"Common.json").exists())

    def test_nested_rows_and_cross_target_isolation(self):
        schema = dict(schemaVersion=1, namespace="Fixture", tables=[
            dict(name="Rewards", group="Battle", file="levels.json", key=["id"], target="server", fields=[
                dict(name="id", type="int"), dict(name="loot", type="rows", detail="Drops")]),
            dict(name="Drops", group="Battle", key=["parent","item"], indexes=["parent"], fields=[
                dict(name="parent", type="int"), dict(name="item", type="int")])])
        file = self.source/"schema.json"
        file.write_text(json.dumps(schema))
        (self.source/"levels.json").write_text('[{"id":2,"loot":[{"item":19}]}]')
        self.command("validate", fail="FormatException")
        schema["tables"][1]["target"] = "server"
        file.write_text(json.dumps(schema))
        self.command("build", "--out", "client")
        self.assertFalse((self.folder/"client/Battle.json").exists())
        self.assertEqual(self.command("get", "--table", "Drops", "--key", "[2,19]"), dict(parent=2,item=19))

    def test_numeric_limits_and_excel_write_type(self):
        args = ["--table", "Rules", "--key", '["standard"]', "--field", "attackDamage", "--value", "3"]
        preview = self.command("export", *args)
        self.command("export", *args, "--apply", "--expected", preview["sourceHash"])
        with zipfile.ZipFile(self.source / "Balance.xlsx") as z:
            sheet = ET.fromstring(z.read(next(n for n in z.namelist() if "worksheets/" in n)))
            cell = sheet.find(".//{*}c[@r='B7']")
            self.assertEqual(cell.get("t"), "n")
            self.assertEqual(cell.find("{*}v").text, "3")
        schema = dict(schemaVersion=1, namespace="Fixture", tables=[
            dict(name="Values", group="Common", file="levels.json", key=["id"], fields=[
                dict(name="id", type="long", max=9007199254740992), dict(name="weight", type="float", max=0.1)])])
        (self.source/"schema.json").write_text(json.dumps(schema))
        data = self.source/"levels.json"
        data.write_text('[{"id":"9007199254740993","weight":0.1}]')
        self.command("validate", fail="OutOfRange")
        data.write_text('[{"id":"9007199254740992","weight":0.1}]')
        self.command("validate")

    # Release the cloned Protobuf.MSBuild.dll before temporary directory cleanup on Windows.
    @mock.patch.dict(os.environ, {"MSBUILDDISABLENODEREUSE": "1"})
    def test_nonzero_starter_after_clone(self):
        game = self.folder/"game"
        script = "Framework/scripts/game.py"
        def run(*args):
            return subprocess.check_output(args, cwd=game, text=True, encoding="utf-8")
        subprocess.run([sys.executable, ENGINE/"scripts/game.py", "create", game, "--mode", "multiplayer",
                        "--non-interactive"], cwd=ENGINE, check=True, stdout=subprocess.DEVNULL)
        rules = game / "Rules/Game.Rules.csproj"
        original = rules.read_bytes()
        run(sys.executable, script, "config", "init")
        self.assertEqual(original, rules.read_bytes())
        (game/"Config/settings.json").write_text('[{"id":"default","initialScore":10}]')
        run(sys.executable, script, "config", "build")
        result = json.loads(run(sys.executable, script, "run").strip().splitlines()[-1])
        self.assertEqual(result["observation"], 11)
        run("dotnet", "build", "Server")
        protected = game / "Server/Generated/GameConfigs.g.cs"
        protected.write_text("// Owned by the project")
        with self.assertRaises(subprocess.CalledProcessError):
            run(sys.executable, script, "config", "build")
        self.assertEqual(protected.read_text(), "// Owned by the project")
        with self.assertRaises(subprocess.CalledProcessError):
            run(sys.executable, script, "config", "build", "--target", "server")
        self.assertEqual(json.loads((game/"artifacts/server-config/game.scenario.json").read_bytes()),
                         json.loads((game/"Unity/Assets/StreamingAssets/Config/game.scenario.json").read_bytes()))

    @mock.patch.dict(os.environ, {"MSBUILDDISABLENODEREUSE": "1"})
    def test_failed_report_rolls_back_new_server_config_and_allows_retry(self):
        game = self.folder / "game"
        tool = [sys.executable, "Framework/scripts/game.py"]
        subprocess.run([sys.executable, ENGINE / "scripts/game.py", "create", game,
                        "--non-interactive"], check=True, stdout=subprocess.DEVNULL)
        subprocess.run([*tool, "config", "init"], cwd=game, check=True, stdout=subprocess.DEVNULL)
        report = game / "artifacts/unity-plugins.json"
        before = report.read_bytes()
        add = [*tool, "add", "multiplayer"]
        inject = """import sys
from pathlib import Path
sys.path.insert(0, 'Framework/scripts')
import game
def fail(root, features):
    assert (root / 'Server/Generated/GameConfigs.g.cs').is_file()
    raise OSError('cannot publish plugin report')
game.record_installation = fail
game.configure(Path.cwd(), ['multiplayer'])
"""
        failed = subprocess.run([sys.executable, "-c", inject], cwd=game, capture_output=True)
        self.assertNotEqual(failed.returncode, 0)
        self.assertIn(b"cannot publish plugin report", failed.stdout + failed.stderr)
        generated = game / "Server/Generated/GameConfigs.g.cs"
        self.assertFalse(generated.exists())
        self.assertEqual(report.read_bytes(), before)
        subprocess.run(add, cwd=game, check=True, stdout=subprocess.DEVNULL)
        self.assertTrue(generated.is_file())
        self.assertTrue(report.is_file())

    def test_types_indexes_and_runtime(self):
        fields = [dict(name="owner", type="int"), dict(name="level", type="int"),
                  dict(name="items", type="Dictionary<int,int>"), dict(name="tags", type="Element[]"),
                  dict(name="points", type="long"), dict(name="chance", type="float"),
                  dict(name="active", type="bool", default=False), dict(name="note", type="string", nullable=True)]
        schema = dict(schemaVersion=1, namespace="Fixture", enums={"Element": ["Ice", "Fire"]},
                      tables=[dict(name="Levels", file="levels.json", key=["owner", "level"],
                                   group="Battle", indexes=["owner"], fields=fields)])
        (self.source/"schema.json").write_text(json.dumps(schema))
        row = dict(owner=5, level=2, items={"6":2,"3":1}, tags=["Ice"], points="9007199254740993", chance=0.25)
        file = self.source/"levels.json"
        file.write_text(json.dumps([row, row]))
        self.command("validate", fail="DuplicateKey")
        file.write_text(json.dumps([dict(row, items={"01":1})]))
        self.command("validate", fail="InvalidIntegerKey")
        file.write_text(json.dumps([row]))
        built = self.command("build", "--out", "out", "--code", "Types.g.cs")
        file.write_text(json.dumps([dict(row,items={"3":1,"6":2})]))
        self.assertEqual(built["version"], self.command("validate")["version"])
        project = ENGINE/"src/AiNative.Config/AiNative.Config.csproj"
        (self.folder/"Sample.csproj").write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
<ItemGroup><ProjectReference Include="{project}"/></ItemGroup></Project>''')
        (self.folder/"Program.cs").write_text('''using AiNative.Config;
using System;
using System.Collections.Generic;
using System.IO;
var plan = new ConfigPlan(File.ReadAllBytes("out/manifest.json"), "client", 1, "Battle");
var bytes = File.ReadAllBytes("out/Battle.json");
var files = new Dictionary<string, byte[]> { ["Battle"] = bytes };
var game = new Fixture.GameConfigs(plan.Bind(files));
var row = game.Levels.Get(5, 2);
if (row.Items[6] != 2 || row.Tags[0] != Fixture.Element.Ice || row.Active || row.Note != null ||
    row.Points != 9007199254740993L || game.Levels.GetByOwner(5).Count != 1 || game.Levels.TryGet(5,3,out _)) return 1;
bytes[0] ^= 1;
try { plan.Bind(files); return 2; } catch (FormatException) { }
return game.Levels.Get(5, 2) == row ? 0 : 3;
''')
        subprocess.run(["dotnet", "run", "--project", "Sample.csproj"], cwd=self.folder, check=True)


if __name__ == "__main__":
    unittest.main()
