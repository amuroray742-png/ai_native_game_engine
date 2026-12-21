"""Compare and verify a pinned framework upgrade in a disposable clone."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile

from game_files import Changes, exclusive
from new_game import git
from game_tools import COMMANDS, SCENE, compile_game, invoke


def prepare(game, *, sync_sdk=True):
    framework = game / "Framework"
    update = Changes(game)
    from game_features import read_json, stage_entry, staged, upgrade_physics_runner
    stage_entry(update)
    if (game / "game.json").is_file() and "physics" in read_json(game, "game.json").get("features", []):
        upgrade_physics_runner(update)
    if sync_sdk:
        update.write("global.json", (framework / "global.json").read_bytes())
    tests = Path("Unity/Assets/Tests")
    if not (game / tests / "ReplayPlayTests.cs").exists():
        source = framework / "templates/singleplayer" / tests
        for name in ("ReplayPlayTests.cs", "ReplayPlayTests.cs.meta"):
            update.write(tests / name, (source / name).read_bytes(), new=True)
        asmdef = tests / "ScorePlayTests.asmdef"
        settings = staged(update, asmdef)
        template = json.loads((framework / "templates/singleplayer" / asmdef).read_bytes())
        if any(ref.startswith("GUID:") for ref in settings.get("references", [])):
            raise ValueError(f"Custom {asmdef} uses GUID references. Integrate ReplayPlayTests manually before upgrading.")
        for key in ("references", "precompiledReferences"):
            for reference in template[key]:
                if reference not in settings.setdefault(key, []):
                    settings[key].append(reference)
        update.json(asmdef, settings)

    def restore_dependencies():
        subprocess.run([sys.executable, "Framework/scripts/game.py", "prepare"], cwd=game, check=True)

    update.apply(after_write=restore_dependencies)


def verify(game, target, out, headless, sync_sdk):
    checkout = game / "Framework"
    # 在隔离副本测量旧版行为。早期 prepare 会改写旧物理加载器，
    # 目标版本的迁移必须以和真实工程相同的原始字节为起点。
    runner = game / "Runner"
    originals = {path: path.read_bytes() for path in (runner / "GamePhysicsLoader.cs", runner / "AiNative.Physics.targets")
                 if path.is_file() and not path.is_symlink()}
    subprocess.run([sys.executable, "Framework/scripts/game.py", "prepare"], cwd=game, check=True)
    compile_game(game, set())
    baseline = invoke(game, "run", "--scenario", SCENE, "--commands", COMMANDS, "--seed", 0)
    for path, data in originals.items():
        if path.read_bytes() != data:
            path.write_bytes(data)
    git(checkout, "checkout", "--detach", target)
    prepare(game, sync_sdk=sync_sdk)
    tool = [sys.executable, "Framework/scripts/game.py"]
    options = ["--headless"] if headless else []
    subprocess.run([*tool, "verify", "--output", str(out / "verification"), *options], cwd=game, check=True)
    return {k: baseline[k] for k in ("accepted", "rejected", "observation")}


def upgrade(root, args):
    framework = root / "Framework"
    if Path(git(framework, "rev-parse", "--show-toplevel")).resolve() != framework:
        raise ValueError("Initialize the pinned Framework submodule before upgrading")
    if (root / "global.json").resolve() != root / "global.json":
        raise ValueError("Expected a project-owned global.json")
    before = git(framework, "rev-parse", "HEAD")
    target = git(framework, "rev-parse", "--verify", "--end-of-options", args.revision + "^{commit}")
    source = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(framework, "status", "--porcelain"):
        raise ValueError("Commit game and Framework changes before upgrading")
    out = args.output.resolve()
    if out == root or root in out.parents and not (root / "artifacts" in out.parents or root / "TestResults" in out.parents):
        raise ValueError("Place the upgrade report outside the game or in TestResults or artifacts")
    out.mkdir(parents=True, exist_ok=False)
    sync_sdk = (root / "global.json").read_bytes() == (framework / "global.json").read_bytes()
    changes = {"from": before, "to": target, "game": source, "headless": args.headless, "syncSdk": sync_sdk,
               "frameworkDiff": git(framework, "diff", "--stat", before, target, "--", "src", "packages", "templates", "scripts")}
    with tempfile.TemporaryDirectory(prefix="game-upgrade-") as temporary:
        candidate = Path(temporary).resolve() / "candidate"
        git(root, "clone", "--quiet", "--no-hardlinks", "--", str(root), str(candidate))
        git(candidate, "clone", "--quiet", "--no-hardlinks", "--", str(framework), "Framework")
        git(candidate / "Framework", "fetch", "--quiet", str(framework), target)
        changes["before"] = verify(candidate, target, out, args.headless, sync_sdk)
        result = json.loads((out / "verification/summary.json").read_bytes())
        if not result["passed"] or not args.headless and not (result.get("unity") or {}).get("compared"):
            raise ValueError("The target did not complete the requested verification")
        changes["after"] = {k: result[k] for k in changes["before"]}
        changes["compatible"] = changes["before"] == changes["after"]
        git(candidate, "add", "--all")
        changes["gameDiff"] = git(candidate, "diff", "--cached", "--stat")
        (out / "upgrade.json").write_text(json.dumps(changes, indent=2), encoding="utf-8")
    print(json.dumps(changes, indent=2))
    if not changes["compatible"]:
        raise ValueError("Game behavior changed. Inspect upgrade.json before migrating the fixture or rules.")
    if not args.apply:
        return
    # 只有本地用户明确选择 --apply 时更新已验证版本。prepare 的写入本身带回滚。
    with exclusive(root / "artifacts/upgrade.lock"):
        if (source != git(root, "rev-parse", "HEAD") or before != git(framework, "rev-parse", "HEAD")
                or git(root, "status", "--porcelain") or git(framework, "status", "--porcelain")):
            raise ValueError("Game or Framework changed during verification")
        branch = git(framework, "branch", "--show-current")
        git(framework, "checkout", "--detach", target)
        try:
            prepare(root, sync_sdk=sync_sdk)
        except BaseException:
            git(framework, "checkout", branch or before)
            raise
