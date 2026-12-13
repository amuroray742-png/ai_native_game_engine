"""Build the game-owned config source and expose the same commands to Editor and Agent."""
import hashlib
import json
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid

from game_files import Changes, exclusive

ENGINE = Path(__file__).resolve().parents[1]
TOOL = ENGINE / 'src/AiNative.Config.Tool'
GRID = ENGINE / 'examples/unity/GridGame'
GAME_SCENE = Path("Unity/Assets/StreamingAssets/game.scenario.json")


def tool(args):
    build = subprocess.run(['dotnet', 'build', TOOL, '-p:RestoreLockedMode=true', '-c', 'Release', '--nologo'],
                           cwd=ENGINE, capture_output=True)
    if build.returncode:
        raise RuntimeError((build.stdout + build.stderr).decode(errors="replace"))
    process = subprocess.run(['dotnet', TOOL / 'bin/Release/net10.0/AiNative.Config.Tool.dll', *args],
                             stdout=subprocess.PIPE)
    if process.returncode:
        sys.stdout.buffer.write(process.stdout)
        raise SystemExit(process.returncode)
    return json.loads(process.stdout)


def init_basic(root):
    scene = json.loads((root / GAME_SCENE).read_bytes())
    if set(scene["configuration"]) != {"initialScore"}:
        raise ValueError("config init is for the basic scoring template.")
    table = dict(name="Settings", group="Common", file="settings.json", key=["id"],
                 fields=[dict(name="id", type="string"), dict(name="initialScore", type="int", min=0)])
    changes = Changes(root)
    changes.json("Config/schema.json", dict(schemaVersion=1, namespace="ScoreSettings", tables=[table]), new=True)
    changes.json("Config/settings.json", [dict(id="default", **scene["configuration"])], new=True)
    project = Path("Rules/Game.Rules.csproj")
    data = (root / project).read_bytes()
    ref = b'    <ProjectReference Include="../Framework/src/AiNative.Config/AiNative.Config.csproj" />\n'
    changes.write(project, data.replace(b"  </ItemGroup>", ref + b"  </ItemGroup>", 1))
    def prepare():
        subprocess.run([sys.executable, ENGINE / 'scripts/game.py', 'prepare'], cwd=root,
                       stdout=sys.stderr, check=True)
    changes.apply(after_write=prepare)


def scenario(root, folder):
    common = json.loads((folder / "Common.json").read_bytes())
    if root == ENGINE:
        scene = json.loads((ENGINE / "examples/data/grid.scenario.json").read_bytes())
        battle = json.loads((folder / "Battle.json").read_bytes())
        level = next(row for row in battle["Levels"] if row["id"] == "tutorial")
        rule = next(row for row in common["Rules"] if row["id"] == level["rulesId"])
        scene["configuration"].update(width=level["width"], height=level["height"],
                                      attackDamage=rule["attackDamage"], actionPointsPerTurn=rule["actionPointsPerTurn"])
        return scene
    scene = json.loads((root / GAME_SCENE).read_bytes())
    scene["configuration"]["initialScore"] = next(row["initialScore"] for row in common["Settings"]
                                                   if row["id"] == "default")
    return scene


def retire_groups(changes, out, stage):
    previous = out / "manifest.json"
    retired = json.loads(previous.read_bytes())["groups"] if previous.exists() else {}
    for generated in stage.glob("*.json"):
        path = out / generated.name
        if generated.name != "manifest.json" and path.exists() and generated.stem not in retired:
            raise ValueError(f"Unexpected output conflict: {path}")
    if not previous.exists() and (out / "game.scenario.json").exists():
        raise ValueError("An existing scenario occupies the output directory.")
    for name, info in retired.items():
        if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]*", name) or name.lower() == "manifest":
            raise ValueError(f"Invalid group: {name}")
        path = out / (name + ".json")
        if not path.exists():
            continue
        if hashlib.sha256(path.read_bytes()).hexdigest() != info["hash"]:
            raise ValueError(f"Modified generated group: {path}")
        if (stage / path.name).exists():
            continue
        changes.write(path, None)
        meta = path.with_name(path.name + ".meta")
        if meta.exists():
            changes.write(meta, None)


def execute(root, args):
    if not args:
        raise ValueError("config: init/list/describe/template/validate/get/build/diff/patch/export")
    grid = root == ENGINE
    source = ENGINE / 'examples/config/GridGame' if grid else root / 'Config'
    assets = (GRID if grid else root / "Unity") / "Assets"
    out = assets / "StreamingAssets/Config"
    code = assets / ("Play/GridTables.g.cs" if grid else "Game/Generated/GameConfigs.g.cs")
    if not grid and not (root / "Runner/Runner.csproj").is_file():
        raise ValueError("Run config from the game or framework root.")
    if args[0] == "init" and not grid:
        init_basic(root)
        return {"ok": True, "source": str(source)}
    if '--root' in args or '--code' in args:
        raise ValueError("For standalone paths use the .NET tool directly.")
    if '--target' in args:
        if args[args.index('--target') + 1] == 'server':
            out = root / "artifacts/server-config"
            code = root / "artifacts/server-code/GameConfigs.g.cs" if grid else root / "Server/Generated/GameConfigs.g.cs"
    if args[0] == 'build' and '--out' not in args:
        with tempfile.TemporaryDirectory() as tmp:
            stage = Path(tmp) / 'tables'
            generated = Path(tmp) / 'GameConfigs.g.cs'
            report = tool([*args, '--root', source, '--out', stage, '--code', generated])
            changes = Changes(root)
            if code.exists() and not code.read_bytes().startswith(b"// <auto-generated/>"):
                raise ValueError(f"Manual source found at {code}")
            retire_groups(changes, out, stage)
            changes.write(code, generated.read_bytes())
            if not grid and code.is_relative_to(assets):
                for path in (code.parent, code):
                    meta = Path(str(path) + ".meta")
                    if not meta.exists():
                        changes.write(meta, f"fileFormatVersion: 2\nguid: {uuid.uuid4().hex}\n".encode())
            for path in sorted(stage.glob("*.json"), key=lambda f: f.name == "manifest.json"):
                changes.write(out / path.name, path.read_bytes())
            # The scene adapter belongs to the example, not the shared config runtime.
            if grid or (source / 'settings.json').exists():
                data = scenario(root, stage)
                changes.json(out / "game.scenario.json", data)
            if not grid and (root / "Server/Server.csproj").exists() and code.is_relative_to(assets):
                server = Path(tmp) / 'server'
                server_code = Path(tmp) / 'ServerConfigs.g.cs'
                tool(["build", "--root", source, "--out", server, "--target", "server", "--code", server_code])
                server_out = root / "artifacts/server-config"
                retire_groups(changes, server_out, server)
                changes.write("Server/Generated/GameConfigs.g.cs", server_code.read_bytes())
                for path in sorted(server.glob("*.json"), key=lambda f: f.name == "manifest.json"):
                    changes.write(server_out / path.name, path.read_bytes())
                if (source / 'settings.json').exists():
                    server_scene = scenario(root, server)
                    if server_scene != data:
                        raise ValueError("Inconsistent client and server scenarios.")
                    changes.json(server_out / "game.scenario.json", server_scene)
            changes.apply()
            return report
    if args[0] == 'diff' and '--out' not in args:
        args = [*args, '--out', out]
    result = tool([*args, '--root', source])
    if args[0] == 'patch' and (grid or (source / "settings.json").exists()):
        folder = Path(result['trial'])
        scene = folder / 'game.scenario.json'
        scene.write_text(json.dumps(scenario(root, folder)) + '\n', encoding="utf-8")
        result['scenario'] = str(scene)
    return result


def main(root, args):
    try:
        if args == ["init"]:
            report = execute(root, args)
        else:
            with exclusive(root / 'artifacts/config.lock'):
                report = execute(root, args)
        print(json.dumps(report, ensure_ascii=False))
    except (OSError, KeyError, IndexError, ValueError, RuntimeError, StopIteration, subprocess.SubprocessError) as error:
        print(json.dumps(dict(ok=False, code="ConfigCommand", message=str(error))))
        raise SystemExit(1)
