"""Build an isolated Windows x64 or macOS ARM64 IL2CPP player, migrate V1 via the menu and restart it."""
import hashlib
import json
import os
import platform
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

from save_release import (check_editor, check_inventory, check_phase, PLAYER_HITS, REQUIRED, PROBES, digest, revision,
                          project_inputs, source_inputs, player_binaries, player_report)
from verify_save_history import prepare_fixture


MAC = sys.platform == "darwin"
TARGET = "macos-arm64" if MAC else "windows-x64"


def profile_root(product):
    if MAC:
        return Path.home() / "Library/Application Support" / ("com.DefaultCompany." + product)
    return Path(os.environ["USERPROFILE"]) / "AppData/LocalLow/DefaultCompany" / product


def smoke_ordinary(player):
    product = (player.parent / "product.txt").read_text(encoding="utf-8-sig")
    if not re.fullmatch(r"SaveSmoke-[a-f0-9]{32}", product):
        raise ValueError("Unexpected ordinary product ID")
    # The generated single-player template declares DefaultCompany.
    data = profile_root(product)
    if data.exists():
        raise ValueError("Expected a fresh ordinary Player profile")
    profile = data / "saves/game/profile-player"
    head = profile / "head-1"
    log = player.parent / "launch.log"
    with subprocess.Popen([str(player_binaries(player.parent, TARGET)[0]), "-batchmode", "-logFile", str(log)]) as process:
        try:
            deadline = time.monotonic() + 90
            while not head.is_file():
                if process.poll() is not None or time.monotonic() > deadline:
                    raise RuntimeError(f"Ordinary Player failed to create a profile. Check {log}")
                time.sleep(0.1)
            time.sleep(1)
            if process.poll() is not None:
                raise RuntimeError("Ordinary Player exited unexpectedly")
            record = head.read_bytes()
            key = record[:64]
            if not re.fullmatch(b"[A-F0-9]{128}", record) or hashlib.sha256(key).hexdigest().upper().encode() != record[64:]:
                raise ValueError("Invalid ordinary commit record")
            manifest = profile / key.decode()
            if digest(manifest).upper().encode() != key:
                raise ValueError("Invalid ordinary manifest")
            body = json.loads(manifest.read_bytes())
            if body["profile"] != "player" or body["revision"] != 1:
                raise ValueError("Ordinary profile was not freshly created")
            shutil.copyfile(head, player.parent / "head-1")
            shutil.copyfile(manifest, player.parent / "manifest.json")
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=20)
    print("SAVE_ORDINARY_LAUNCHED", body["id"])


def audit_player(player, kind, framework_revision):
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
    executable, assembly = player_binaries(player.parent, TARGET)
    if MAC:
        for binary in (executable, assembly):
            if subprocess.check_output(["lipo", "-archs", str(binary)], text=True).strip() != "arm64":
                raise ValueError(f"Expected arm64 Player binary: {binary}")
    build = {"kind": kind, "target": TARGET, "probe": probe, "revision": framework_revision,
             "product": (player.parent / "product.txt").read_text(encoding="utf-8-sig"),
             "inputs": digest(player.parent.parent / "inputs.json"),
             "settings": digest(player.parents[2] / "Unity/ProjectSettings/ProjectSettings.asset"),
             "assembly": digest(assembly),
             "executable": digest(executable), "inventory": digest(player.parent / "assemblies.txt")}
    (player.parent / "build.json").write_text(json.dumps(build, indent=2) + "\n", encoding="utf-8")
    print(f"SAVE_ISOLATION_OK {kind}")
    return build["product"]


def verify(folder):
    if not (MAC and platform.machine() == "arm64" or sys.platform == "win32"):
        raise ValueError("Use Windows or an Apple Silicon Mac")
    root = Path(__file__).resolve().parents[1]
    if folder.exists():
        raise ValueError("Use a new project name and output directory for the acceptance run")
    sha = revision(root)
    source = source_inputs(root)
    subprocess.run([sys.executable, "scripts/game.py", "create", str(folder), "--save", "--non-interactive"],
                   cwd=root, check=True)
    assets = folder / "Unity/Assets"
    for name in PROBES:
        target = assets / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy(root / "tests/scaffold" / target.name, target)
    output = folder / "TestResults"
    output.mkdir(exist_ok=True)
    generated = project_inputs(folder)
    (output / "inputs.json").write_text(json.dumps(dict(source=source, project=generated), indent=2), encoding="utf-8")

    def check_inputs():
        if (revision(root) != sha or source_inputs(root) != source or revision(folder / "Framework") != sha or
                source_inputs(folder / "Framework", unity_import=True) != source or project_inputs(folder) != generated):
            raise ValueError("Player inputs changed during verification")

    check_inputs()
    run_checks(folder, output, sha, check_inputs)
    check_inputs()
    evidence = player_report(folder, target=TARGET)
    (output / "player-report.json").write_text(json.dumps(dict(target=TARGET, **evidence), indent=2) + "\n",
                                               encoding="utf-8")


def run_checks(folder, output, sha, check_inputs):
    (output / "framework.txt").write_text(sha + "\n", encoding="ascii")
    subprocess.run(["unity", "test", str(folder / "Unity"), "--mode", "EditMode", "--timeout", "600",
                    "--output", str(output / "editor.xml"), "--format", "json"], check=True)
    check_editor(output / "editor.xml")
    isolation = {"protectedPhases": []}
    filename = "Game.app" if MAC else "Game.exe"
    for kind in ("ordinary", "acceptance"):
        check_inputs()
        player = output / kind / filename
        subprocess.run(["unity", "build", str(folder / "Unity"), "--target", "StandaloneOSX" if MAC else "StandaloneWindows64",
                        "--execute-method", "SaveAcceptanceBuild.Build", "--timeout", "1800",
                        "--output", str(player), "--format", "json", "--log-file", str(output / f"{kind}.log")],
                       check=True, env=dict(os.environ, AINATIVE_SAVE_BUILD=kind))
        check_inputs()
        isolation[kind] = audit_player(player, kind, sha)
    smoke_ordinary(output / "ordinary" / filename)
    player = output / "acceptance" / filename
    product = isolation["acceptance"]
    if not re.fullmatch("SaveProbe-[a-f0-9]{32}", product):
        raise ValueError("Unexpected acceptance product ID")
    data = profile_root(product)
    data.mkdir(exist_ok=False)
    sentinel = data / "saves/game"
    sentinel.parent.mkdir()
    sentinel.write_bytes(product.encode())
    sentinel.chmod(0o444)
    modified = sentinel.stat().st_mtime_ns
    fixture = output / "frozen-v1"
    expected = prepare_fixture(fixture)
    for phase in PLAYER_HITS:
        log = output / f"{phase}.log"
        subprocess.run([str(player_binaries(player.parent, TARGET)[0]), "-batchmode", "-logFile", str(log)], timeout=660 if phase == "timing" else 100, check=True,
                       env=dict(os.environ, AINATIVE_SAVE_PHASE=phase, AINATIVE_SAVE_FIXTURE=str(fixture.resolve()),
                                AINATIVE_SAVE_ARCHIVE=expected["sha256"], AINATIVE_SAVE_EXPECTED=json.dumps(expected)))
        if (sentinel.read_bytes() != product.encode() or sentinel.stat().st_mtime_ns != modified or
                os.access(sentinel, os.W_OK) or not (data / "saves/acceptance/profile-player/lease").is_file()):
            raise ValueError("Player save root isolation failed")
        isolation["protectedPhases"].append(phase)
        measurements = check_phase(log, phase, product)
        if phase == "timing":
            (output / "timing.json").write_text(json.dumps(measurements, indent=2) + "\n", encoding="utf-8")
        print("SAVE_OK", phase)
    (output / "isolation.json").write_text(json.dumps(isolation, indent=2), encoding="utf-8")


def archive(project, destination):
    destination.mkdir(parents=True, exist_ok=False)
    folder = project / "TestResults"
    for name in REQUIRED:
        if (folder / name).is_file():
            (destination / name).parent.mkdir(exist_ok=True)
            shutil.copyfile(folder / name, destination / name)
    files = {p.relative_to(destination).as_posix(): digest(p) for p in destination.rglob("*") if p.is_file()}
    (destination / "archive.json").write_text(json.dumps(files, indent=2) + "\n", encoding="utf-8")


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
