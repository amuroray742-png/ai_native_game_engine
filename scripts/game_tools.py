"""Commands run from a game's own locked Framework checkout."""
import hashlib
import json
import os
import platform
import shutil
import statistics
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

from game_native import host_library, valid_native
from prepare_game import installed_plugins
from new_game import git
from unity_packages import local_packages

CONFIG_SCENE = "Unity/Assets/StreamingAssets/Config/game.scenario.json"
SCENE = CONFIG_SCENE if Path(CONFIG_SCENE).exists() else "Unity/Assets/StreamingAssets/game.scenario.json"
COMMANDS = "click.commands.json"
RUNNER = "Runner/bin/Release/net10.0/Runner.dll"


def register(commands):
    for name in ("doctor", "run", "test", "verify", "build", "benchmark", "upgrade", "report"):
        parser = commands.add_parser(name, help={
            "doctor": "check this game's tools and prepared assemblies",
            "run": "run a scenario with the game Runner",
            "test": "build and execute the game fixture and PlayMode suite",
            "verify": "verify replay, save continuity and Unity checkpoints",
            "build": "build a desktop Unity Player", "benchmark": "time repeated CLI processes",
            "upgrade": "preview or apply a verified Framework revision", "report": "combine result directories"
        }[name])
        if name in ("verify", "test", "benchmark"):
            parser.add_argument("--output", type=Path, required=True)
        if name in ("run", "test", "verify", "benchmark"):
            parser.add_argument("--scenario", default=SCENE)
            parser.add_argument("--commands", default=COMMANDS)
            parser.add_argument("--seed", type=int, default=0)
        if name in ("doctor", "verify", "test", "upgrade"):
            parser.add_argument("--headless", action="store_true", help="omit Unity; recorded in the result")
        if name == "run":
            parser.add_argument("--trace", default="digest")
        if name == "benchmark":
            parser.add_argument("--rounds", type=int, default=5)
        if name == "build":
            parser.add_argument("--target", choices=("macos", "windows", "linux"), required=True)
            parser.add_argument("--output", type=Path, required=True)
        if name == "report":
            parser.add_argument("reports", type=Path, nargs="+")
        if name == "upgrade":
            parser.add_argument("revision", help="fetched Git tag or commit, checked in an isolated clone")
            parser.add_argument("--output", type=Path, required=True)
            parser.add_argument("--apply", action="store_true")


def record(path, data):
    with path.open("x", encoding="utf-8") as out:
        json.dump(data, out, ensure_ascii=False, indent=2)


def doctor(root, features, headless, *, player=None):
    required = ["git", "dotnet"]
    if not headless:
        required.append("unity")
    if "multiplayer" in features:
        required.append("openssl")
    checks = {name: shutil.which(name) for name in required}
    checks["sdk"] = subprocess.check_output(["dotnet", "--version"], text=True, cwd=root).strip()
    checks["packages"] = sorted(local_packages(root / "Unity"))
    checks["plugins"] = installed_plugins(root, features, player=player)
    plugins = root / "Unity/Assets/Plugins/Framework"
    dlls = ["AiNative.Core", "AiNative.Hosting"]
    if "multiplayer" in features:
        dlls.extend(["Google.Protobuf", "AiNative.Multiplayer.Protocol"])
    if "physics" in features:
        dlls.extend(["AiNative.Physics", "AiNative.Physics.Jolt"])
        rid, name = host_library()
        source = root / "artifacts/physics" / rid
        bridge = plugins / ("macOS" if rid == "osx-arm64" else "x86_64") / name
        checks[rid] = (valid_native(source, git(root / "Framework", "rev-parse", "HEAD"), rid, name)
                       and bridge.exists() and bridge.read_bytes() == (source / name).read_bytes())
    for dll in dlls:
        checks[dll] = (plugins / (dll + ".dll")).is_file()
    if not headless and checks["unity"]:
        version = (root / "Unity/ProjectSettings/ProjectVersion.txt").read_text().splitlines()[0].split()[1]
        inventory = json.loads(subprocess.check_output(["unity", "editors", "--installed", "--format", "json"]))
        checks[version] = any(i["version"] == version for i in inventory["data"]["items"])
    print(json.dumps({"checks": checks, "headless": headless}, indent=2))
    if not all(checks.values()):
        raise ValueError("Missing game dependencies. Install the listed tools and run game.py prepare.")


def compile_game(root, features):
    for project in ("Runner", "Server") if "multiplayer" in features else ("Runner",):
        subprocess.run(["dotnet", "build", project, "-c", "Release"], cwd=root, check=True, stdout=sys.stderr)


def invoke(root, *args):
    run = subprocess.run(["dotnet", RUNNER, *map(str, args)], capture_output=True, cwd=root)
    if run.returncode:
        raise ValueError((run.stderr or run.stdout).decode(errors="replace")[:1500])
    return json.loads(run.stdout)


def play_tests(root, out, args):
    replay = out / "unity.replay.json"
    compare = args.action == "verify"
    env = os.environ.copy()
    if compare:
        env.update(AINATIVE_SCENE=str((root / args.scenario).resolve()), AINATIVE_SEED=str(args.seed),
                   AINATIVE_COMMANDS=str((root / args.commands).resolve()), AINATIVE_REPLAY_OUTPUT=str(replay))
    xml = out / "play.xml"
    subprocess.run(["unity", "test", str(root / "Unity"), "--mode", "PlayMode", "--output", str(xml),
                    "--timeout", "600", "--format", "json"], check=True, cwd=root, env=env, stdout=sys.stderr)
    cases = list(ET.parse(xml).iter("test-case"))
    if not cases or any(case.get("result") != "Passed" for case in cases):
        raise ValueError(f"Incomplete PlayMode run: {xml}")
    if compare:
        result = invoke(root, "compare", "--expected", out / "replay.json", "--actual", replay)
        return {"tests": len(cases), "compared": result["comparedCheckpoints"]}
    return {"tests": len(cases), "compared": None}


def check(root, features, args):
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"framework": git(root / "Framework", "rev-parse", "HEAD"), "action": args.action,
              "features": sorted(features), "platform": platform.platform(), "seed": args.seed,
              "passed": False, "unity": None}
    try:
        if args.action == "verify" and not args.headless and not (root / "Unity/Assets/Tests/ReplayPlayTests.cs").is_file():
            raise ValueError("Unity replay test missing. See Framework/docs/game-tools.md for upgrade steps.")
        compile_game(root, features)
        for key in ("scenario", "commands"):
            path = root / getattr(args, key)
            report[key] = {"name": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
        common = ["run", "--scenario", args.scenario, "--seed", args.seed, "--commands", args.commands]
        if args.action == "benchmark":
            if not 1 <= args.rounds <= 1000:
                raise ValueError("Use 1 to 1000 rounds")
            first = invoke(root, *common, "--trace", "digest")["finalCheckpoint"]
            samples = []
            for _ in range(args.rounds):
                start = time.perf_counter()
                result = invoke(root, *common, "--trace", "digest")
                samples.append((time.perf_counter() - start) * 1000)
                if result["finalCheckpoint"] != first:
                    raise ValueError("Unstable benchmark final checkpoint")
            report.update(processMs=samples, medianMs=statistics.median(samples), maxMs=max(samples))
        else:
            replay = out / "replay.json"
            saved = out / "snapshot.json"
            result = invoke(root, *common, "--snapshot-out", saved, "--replay-out", replay)
            report.update(accepted=result["accepted"], rejected=result["rejected"], observation=result["observation"])
            if args.action == "verify":
                matched = invoke(root, "replay", "--input", replay)
                if matched["code"] != "ReplayMatched" or result["observation"] != matched["observation"]:
                    raise ValueError("Replay mismatch")
                ops = json.loads((root / args.commands).read_bytes())["operations"]
                cuts = [i + 1 for i, op in enumerate(ops) if op["op"] == "advance"]
                cut = cuts[(len(cuts) - 1) // 2] if len(cuts) > 1 else 0
                record(out / "prefix.json", {"formatVersion": 2, "operations": ops[:cut]})
                record(out / "suffix.json", {"formatVersion": 2, "operations": ops[cut:]})
                invoke(root, *common[:-1], out / "prefix.json", "--snapshot-out", out / "mid.json")
                restored = invoke(root, "run", "--snapshot", out / "mid.json", "--commands", out / "suffix.json",
                                  "--snapshot-out", out / "resumed.json")
                if result["observation"] != restored["observation"] or saved.read_bytes() != (out / "resumed.json").read_bytes():
                    raise ValueError("Restored observation differs")
                report["replay"] = matched["code"]
            if not args.headless:
                report["plugins"] = installed_plugins(root, features)
                report["unity"] = play_tests(root, out, args)
        report["passed"] = True
    finally:
        record(out / "summary.json", report)
    print(json.dumps(report, ensure_ascii=False))


def build(root, features, args):
    targets = {"macos": ("StandaloneOSX", "Game.app"), "windows": ("StandaloneWindows64", "Game.exe"),
               "linux": ("StandaloneLinux64", "Game.x86_64")}
    target, filename = targets[args.target]
    if args.target == "linux" and "multiplayer" in features:
        raise ValueError("The multiplayer asset bundle requires a Windows or macOS Player")
    if "physics" in features:
        rid, _ = host_library()
        if {"osx-arm64": "macos", "win-x64": "windows", "linux-x64": "linux"}[rid] != args.target:
            raise ValueError("Build physics players on the matching platform")
    if 'localization' in features:
        from game_localization import validate_prepared
        validate_prepared(root)
    doctor(root, features, False, player=args.target)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    command = ["unity", "build", str(root / "Unity"), "--target", target, "--timeout", "1800",
               "--output", str(out / filename), "--format", "json", "--log-file", str(out / "build.log")]
    if args.target == "macos":
        # Unity CLI treats .app as a directory. Writing its manifest there breaks the signed bundle.
        command.extend(["--provenance-path", str(out / "unity-build.provenance.json")])
    if "multiplayer" in features:
        command.extend(["--execute-method", "GameRooms.Editor.RoomMenuBuild.BuildPlayer"])
    subprocess.run(command, cwd=root, check=True)
    if not (out / filename).exists():
        raise ValueError(f"Player missing: {out / filename}")


def show_reports(paths):
    rows = []
    for path in paths:
        row = json.loads((path / "summary.json").read_bytes())
        if type(row.get("passed")) is not bool:
            raise ValueError(f"Invalid summary in {path}")
        rows.append(row)
    passed = all(row["passed"] for row in rows)
    print(json.dumps({"passed": passed, "reports": rows}, indent=2, ensure_ascii=False))
    if not passed:
        raise SystemExit(1)


def run_tool(root, features, args):
    if args.action == "doctor":
        doctor(root, features, args.headless)
    elif args.action == "run":
        compile_game(root, features)
        raise SystemExit(subprocess.call(["dotnet", RUNNER, "run", "--scenario", args.scenario,
                                          "--commands", args.commands, "--seed", str(args.seed),
                                          "--trace", args.trace], cwd=root))
    elif args.action == "report":
        show_reports(args.reports)
    elif args.action == "build":
        build(root, features, args)
    elif args.action == "upgrade":
        from game_upgrade import upgrade
        upgrade(root, args)
    else:
        check(root, features, args)
