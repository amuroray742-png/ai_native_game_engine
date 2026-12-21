"""Build an isolated Windows IL2CPP player, migrate V1 via the menu and restart it."""
from pathlib import Path
import os
import shutil
import subprocess
import sys

from verify_saves import check_editor, check_inventory, check_phase


def audit_player(player, kind):
    backup = player.parent / "Game_BackUpThisFolder_ButDontShipItWithYourGame"
    managed = {p.name for p in (backup / "Managed").glob("*.dll")}
    check_inventory(managed)
    generated = backup / "il2cppOutput"
    if not (generated / "Game.PlayerSave.cpp").is_file():
        raise RuntimeError(f"Missing {kind} IL2CPP evidence")
    probe = any(b"SavePlayerProbe" in p.read_bytes() for p in generated.glob("Game.PlayerSave*.cpp"))
    if probe != (kind == "acceptance"):
        raise RuntimeError(f"Unexpected {kind} test controls")
    (player.parent / "assemblies.txt").write_text("\n".join(sorted(managed)) + "\n", encoding="utf-8")
    print(f"SAVE_ISOLATION_OK {kind}")


def verify(folder):
    root = Path(__file__).resolve().parents[1]
    if folder.exists():
        raise ValueError("Use a new project name and output directory for the acceptance run")
    subprocess.run([sys.executable, "scripts/game.py", "create", str(folder), "--save", "--non-interactive"],
                   cwd=root, check=True)
    assets = folder / "Unity/Assets"
    (assets / "Editor").mkdir(exist_ok=True)
    shutil.copy(root / "tests/scaffold/SavePlayerProbe.cs", assets / "PlayerSave")
    shutil.copy(root / "tests/scaffold/SaveAcceptanceBuild.cs", assets / "Editor")
    for name in ("SaveSample.cs", "SaveSampleCodec.cs", "SaveTiming.cs"):
        shutil.copy(root / "tests/scaffold" / name, assets / "PlayerSave")
    output = folder / "TestResults"
    output.mkdir(exist_ok=True)
    probe = assets / "Editor/SaveEditorProbe"
    probe.mkdir()
    for suffix in (".asmdef", ".cs"):
        shutil.copy(root / "tests/scaffold" / ("SaveEditorProbe" + suffix), probe)
    run_checks(folder, output)


def run_checks(folder, output):
    subprocess.run(["unity", "test", str(folder / "Unity"), "--mode", "EditMode", "--timeout", "600",
                    "--output", str(output / "editor.xml"), "--format", "json"], check=True)
    check_editor(output / "editor.xml")
    for kind in ("ordinary", "acceptance"):
        player = output / kind / "Game.exe"
        subprocess.run(["unity", "build", str(folder / "Unity"), "--target", "StandaloneWindows64",
                        "--execute-method", "SaveAcceptanceBuild.Build", "--timeout", "1800",
                        "--output", str(player), "--format", "json", "--log-file", str(output / f"{kind}.log")],
                       check=True, env=dict(os.environ, AINATIVE_SAVE_BUILD=kind))
        audit_player(player, kind)
    player = output / "acceptance/Game.exe"
    for phase in ("upgrade", "restart", "timing"):
        log = output / f"{phase}.log"
        subprocess.run([str(player), "-batchmode", "-logFile", str(log)], timeout=660 if phase == "timing" else 100, check=True,
                       env=dict(os.environ, AINATIVE_SAVE_PHASE=phase))
        measurements = check_phase(log, phase)
        if phase == "timing":
            import json
            (output / "timing.json").write_text(json.dumps(measurements, indent=2) + "\n", encoding="utf-8")
        print("SAVE_OK", phase)


def archive(project, destination):
    destination.mkdir(parents=True, exist_ok=False)
    if (project / "Framework/.git").exists():
        sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=project / "Framework")
        (destination / "framework.txt").write_bytes(sha)
    folder = project / "TestResults"
    for name in ("editor.xml", "timing.json", "upgrade.log", "restart.log", "timing.log",
                 "ordinary/assemblies.txt", "acceptance/assemblies.txt"):
        if (folder / name).is_file():
            (destination / name).parent.mkdir(exist_ok=True)
            shutil.copyfile(folder / name, destination / name)


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path)
    parser.add_argument("--archive", type=Path)
    args = parser.parse_args()
    project = args.project.resolve()
    if project.exists():
        parser.error("An unused workspace is required")
    try:
        verify(project)
    finally:
        if args.archive:
            archive(project, args.archive.resolve())
