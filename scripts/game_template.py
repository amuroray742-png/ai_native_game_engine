"""Create a game-owned ruleset and its first playable fixture from the pinned template."""
import hashlib
import json
from pathlib import Path
import tempfile
import shutil

PRESETS = ("basic", "turn-based", "realtime", "realtime-physics")
GAMES = {"turn-based": ("last-stone", 9), "realtime": ("relay-run", 5), "realtime-physics": ("puck-rush", 3)}


def commands(preset, goal):
    ops = []

    def step(right, seat, count):
        ops.append({"op": "submit", "command": {"type": "Right" if right else "Left", "seat": seat}})
        ops.extend({"op": "advance"} for _ in range(count))

    if preset == "turn-based":
        for i in range((goal + 1) // 2):
            step(i * 2 + 1 < goal, i % 2, 1)
    elif preset == "realtime":
        for i in range(goal):
            step(i % 2 == 0, i % 2, 10)
    else:
        step(True, 0, 6)
        step(True, 1, 36)
    return {"formatVersion": 2, "operations": ops}


def configure_challenge(project, preset, templates=None):
    if preset == "basic":
        return
    game_id, goal = GAMES[preset]
    assets = project / "Unity/Assets"
    source = (templates or project / "Framework/templates") / "challenge"
    for original, name, target in (
            ("Game/ScoreScreen", "ChallengeScreen", "ChallengeScreen"),
            ("Game/Rules/ScoreRules", preset, "Round"),
            ("Game/Hosting/ScoreModule", "ChallengeModule", "ChallengeModule"),
            ("Tests/ScorePlayTests", "ChallengePlayTests", "ChallengePlayTests")):
        old = assets / (original + ".cs")
        new = old.with_name(target + ".cs")
        old.rename(new)
        old.with_suffix(".cs.meta").rename(new.with_suffix(".cs.meta"))
        shutil.copyfile(source / (name + ".cs"), new)
    for name, target in (("Board", "Rules/Board"), (preset + ".Hosting", "Hosting/RoundCodec")):
        destination = assets / ("Game/" + target + ".cs")
        shutil.copyfile(source / (name + ".cs"), destination)
        shutil.copyfile(source / (destination.name + ".meta"), destination.with_suffix(".cs.meta"))
    if preset == "realtime-physics":
        for layer, dependency in (("Rules", "AiNative.Physics"), ("Hosting", "AiNative.Physics.Jolt")):
            path = project / layer / f"Game.{layer}.csproj"
            reference = f'    <ProjectReference Include="../Framework/src/{dependency}/{dependency}.csproj" />\n'
            path.write_text(path.read_text().replace("  </ItemGroup>", reference + "  </ItemGroup>"))
            path = assets / f"Game/{layer}/Game.{layer}.asmdef"
            asm = json.loads(path.read_bytes())
            dlls = asm["precompiledReferences"]
            dlls.append("AiNative.Physics.dll")
            if layer == "Hosting":
                dlls.append("AiNative.Physics.Jolt.dll")
            path.write_text(json.dumps(asm, indent=2) + "\n")
    scene = {"formatVersion": 2, "gameId": game_id, "gameVersion": 1, "configuration": {"goal": goal}}
    for path, data in ((assets / "StreamingAssets/game.scenario.json", scene),
                       (project / "click.commands.json", commands(preset, goal))):
        path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    entry = project / "Runner/Program.cs"
    entry.write_bytes(adapt_entry(entry))
    shutil.copyfile(source / "README.md", project / "README.md")


def adapt_entry(entry):
    return entry.read_bytes().replace(b"using ClickGame;", b"using Challenge;").replace(b"new ScoreModule()", b"new ChallengeModule()")


# 只有识别出的旧模板才能自动拆分。计分游戏自己的规则和模块按原字节保留。
OLD_CHALLENGE = {
    "turn-based": "80d4fbc444982c4b366728325018bd0fbf8c7b6d7cf389bd57c41f1de65ca938",
    "realtime": "85d8c8b7f991b87c5812fba338c343c37ac16aa15e798d1b0669709e2307ce70",
    "realtime-physics": "0da04762577b19f46951ea683ffb56baf0212630c09999d4079a2899a6634fbe",
    "ChallengeModule": "fb30026391e2fb7415af4602dbb4e63b9c359cb9c547e7c82f03296a1838feba",
}


def migrate_layers(changes):
    from game_features import assembly_guid, staged, wire_physics_layers

    root = changes.root
    templates = root / "Framework/templates"
    assets = Path("Unity/Assets/Game")
    rules = assets / "Rules"
    hosting = assets / "Hosting"
    score = (root / rules / "ScoreModule.cs").is_file()
    if not score and not (root / rules / "ChallengeModule.cs").is_file():
        if not (root / "Hosting/Game.Hosting.csproj").is_file():
            raise ValueError("Custom rules project. Split Game.Rules and Game.Hosting before migration.")
        return
    if (root / hosting).exists() and any((root / hosting).iterdir()):
        raise ValueError(f"Custom {hosting}. Split the existing module manually.")

    def digest(path):
        return hashlib.sha256((root / path).read_bytes().replace(b"\r\n", b"\n")).hexdigest()

    project = Path("Rules/Game.Rules.csproj")
    if (root / project).exists() and digest(project) not in (
            "d8cee085b5bd5caa59409a0b9adb9fdd8e2ca46edb14bd1bcd5467c95a80206d",
            "f266c708724143c6af01469585e1d60481dffdb2a4d48e14d260901aecc09529"):
        raise ValueError(f"Custom {project}. Split Rules and Hosting before upgrading.")
    asm = rules / "Game.Rules.asmdef"
    if (root / asm).exists() and staged(changes, asm) != {"name": "Game.Rules", "noEngineReferences": True}:
        raise ValueError(f"Custom {asm}. Review its dependencies before upgrading.")

    preset = "basic" if score else staged(changes, "game.json")["template"]
    if not score and (preset not in GAMES or digest(rules / "Round.cs") != OLD_CHALLENGE[preset]
                      or digest(rules / "ChallengeModule.cs") != OLD_CHALLENGE["ChallengeModule"]):
        raise ValueError("Custom challenge. Split Round and RoundCodec manually before upgrading.")
    with tempfile.TemporaryDirectory() as folder:
        sample = Path(folder)
        shutil.copytree(templates / "singleplayer", sample, dirs_exist_ok=True)
        configure_challenge(sample, preset, templates)
        for path in (project, asm):
            changes.write(path, (sample / path).read_bytes())
        asm_meta = asm.with_suffix(".asmdef.meta")
        if not (root / asm_meta).exists():
            changes.write(asm_meta, (sample / asm_meta).read_bytes(), new=True)
        for path in (Path("Hosting/Game.Hosting.csproj"), assets / "Hosting.meta", hosting / "Game.Hosting.asmdef",
                     hosting / "Game.Hosting.asmdef.meta"):
            changes.write(path, (sample / path).read_bytes(), new=True)
        if not score:
            changes.write(rules / "Round.cs", (sample / rules / "Round.cs").read_bytes())
            for path in (rules / "Board.cs", hosting / "RoundCodec.cs"):
                for file in (path, path.with_suffix(".cs.meta")):
                    changes.write(file, (sample / file).read_bytes(), new=True)
        module = "ScoreModule.cs" if score else "ChallengeModule.cs"
        for name in (module, module + ".meta"):
            source = root / rules / name
            content = source if score or name.endswith(".meta") else sample / hosting / name
            changes.write(hosting / name, content.read_bytes(), new=True)
            changes.remove(rules / name)

        for path in (assets / "Game.Play.asmdef", Path("Unity/Assets/Tests/ScorePlayTests.asmdef")):
            if not (root / path).exists():
                continue
            settings = staged(changes, path)
            refs = settings.setdefault("references", [])
            use_guids = any(ref.startswith("GUID:") for ref in refs)
            for layer in ("Rules", "Hosting"):
                name = "Game." + layer
                meta = assets / layer / (name + ".asmdef.meta")
                guid = assembly_guid((root if (root / meta).exists() else sample) / meta)
                if name not in refs and guid not in refs:
                    refs.append(guid if use_guids else name)
            if path.name == "ScorePlayTests.asmdef" and settings.get("overrideReferences"):
                dlls = settings.setdefault("precompiledReferences", [])
                for dll in ("AiNative.Hosting.dll", "System.Text.Json.dll"):
                    if dll not in dlls:
                        dlls.append(dll)
            changes.json(path, settings)

    for path in ("Runner/Runner.csproj", "Server/Server.csproj"):
        if not (root / path).is_file():
            continue
        content = (root / path).read_bytes()
        old = b'<ProjectReference Include="../Rules/Game.Rules.csproj" />'
        if old not in content:
            old = b'<Compile Include="../Unity/Assets/Game/Rules/**/*.cs" Link="Rules/%(RecursiveDir)%(Filename)%(Extension)" />'
        if content.count(old) != 1:
            raise ValueError(f"Custom {path}. Reference Game.Hosting manually before upgrading.")
        reference = b'<ProjectReference Include="../Hosting/Game.Hosting.csproj" />'
        if path.startswith("Server/") and b"AiNative.Config.csproj" not in content:
            reference += b"\n" + b'    <ProjectReference Include="../Framework/src/AiNative.Config/AiNative.Config.csproj" Condition="Exists(\'Generated/GameConfigs.g.cs\')" />'
        changes.write(path, content.replace(old, reference))

    if (root / "game.json").is_file() and "physics" in staged(changes, "game.json").get("features", []):
        wire_physics_layers(changes, direct=score)
