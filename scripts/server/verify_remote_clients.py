"""Verify two GridGame clients against the same six-tick reconnect duel on Windows or macOS."""

import argparse
import json
import platform
import plistlib
from pathlib import Path
import re
import shutil
import subprocess
import time

from local_run import ROOT, RESULTS, check_service_logs, load, new_id, run_path, save
from start_local import start
from stop_local import stop
from verify_unity import compare_duels, unity_grid
from unity_packages import copy_verification_project, verification_workspace
from verify_unity_players import run_unity, sha256


BUILDER = "AiNative.Examples.GridGame.Play.Editor.GridPlayerBuild"


def prepare(report, mode):
    unity_grid.prepare()
    workspace = verification_workspace(report)
    project = copy_verification_project(unity_grid.PROJECT, workspace)
    player = workspace / "player" / ("GridGame.app" if mode == "macos" else "GridGame.exe")
    run_unity(project, report, "content", "AiNative.Examples.GridGame.Play.Editor.GridUiBuilder.BuildContent", player)
    if mode in ("il2cpp", "macos"):
        method = ".MacIl2Cpp" if mode == "macos" else ".Il2Cpp"
        run_unity(project, report, "build", BUILDER + method, player)
        if mode == "macos":
            player = mac_executable(player)
        return [[str(player)], [str(player)]]
    peer = copy_verification_project(project, workspace / "peer")
    run_unity(peer, report, "peer-content", "AiNative.Examples.GridGame.Play.Editor.GridUiBuilder.BuildContent", player)
    inventory = json.loads(subprocess.check_output(["unity", "editors", "--installed", "--format", "json"]))
    version = (project / "ProjectSettings/ProjectVersion.txt").read_text().splitlines()[0].split()[1]
    editor = next(entry["location"] for entry in inventory["data"]["items"] if entry["version"] == version)
    if Path(editor).suffix == ".app":
        editor = str(Path(editor) / "Contents/MacOS/Unity")
    return [[editor, "-projectPath", str(p), "-executeMethod", BUILDER + ".RunRemoteEditor"] for p in (project, peer)]


def mac_executable(app):
    with (app / "Contents/Info.plist").open("rb") as stream:
        name = plistlib.load(stream)["CFBundleExecutable"]
    return (app / "Contents/MacOS" / name).resolve(strict=True)


def play_pair(commands, report, ports, graphics):
    processes = []
    try:
        for seat, command in zip(("A", "B"), commands):
            args = [*command, graphics, "-screen-fullscreen", "0", "-screen-width", "640", "-screen-height", "480",
                    "-remoteSmokeSeat", seat, "-remoteSmokeOutput", str(report), "-logFile", str(report / (seat + ".log")),
                    "-remoteGateway1", str(ports["gateway-1"]), "-remoteGateway2", str(ports["gateway-2"])]
            processes.append(subprocess.Popen(args, cwd=ROOT))
        deadline = time.monotonic() + 360
        while any(p.poll() is None for p in processes):
            if any(p.poll() not in (None, 0) for p in processes) or time.monotonic() >= deadline:
                raise RuntimeError(f"Remote clients did not complete. See {report}")
            time.sleep(0.25)
        if any(p.returncode for p in processes):
            raise RuntimeError(f"Remote clients exited with errors. See {report}")
    finally:
        for p in processes:
            if p.poll() is None:
                p.kill()
            p.wait()
    for seat in ("A", "B"):
        log = report / (seat + ".log")
        exception = re.search(r"^[\w.]*Exception:.*", log.read_text(encoding="utf-8", errors="replace"), re.MULTILINE)
        if exception:
            raise RuntimeError(f"Client {seat} logged {exception.group(0)}; see {log}")
    save(report / "remote-frames.json", load(report / "A-frames.json") + load(report / "B-frames.json"))
    save(report / "clients.json", {"processIds": [p.pid for p in processes], "exitCodes": [p.returncode for p in processes],
                                  "reconnectToOperableMs": float((report / "reconnect-ms.txt").read_text())})


def verify(run_id, mode, built_player=None):
    output = RESULTS / run_path(run_id).name
    report = output / mode
    report.mkdir(parents=True, exist_ok=False)
    if mode == "macos" and platform.system() != "Darwin":
        raise ValueError("macOS acceptance requires a Mac")
    if built_player is not None:
        if mode == "macos":
            executable = mac_executable(built_player)
        elif mode == "il2cpp" and built_player.is_file():
            executable = built_player.resolve()
        else:
            raise ValueError("--built-player requires an IL2CPP Player")
        commands = [[str(executable)] for _ in range(2)]
    else:
        commands = prepare(report, mode)
    if mode == "macos":
        player = Path(commands[0][0])
        arch = subprocess.check_output(["lipo", "-archs", str(player)], text=True).strip()
        if arch != "arm64":
            raise RuntimeError("Expected an Apple Silicon Player, got " + arch)
        assembly = player.parent.parent / "Frameworks/GameAssembly.dylib"
        save(report / "player-build.json", {"backend": "IL2CPP", "target": "StandaloneOSX", "architecture": arch,
             "app": str(player.parents[2]), "sha256": {path.name: sha256(path) for path in (player, assembly)}})
        result = report / "single.json"
        subprocess.run([str(player), "-force-metal", "-screen-fullscreen", "0", "-screen-width", "900",
                        "-screen-height", "650", "-playerSmokeResult", str(result), "-logFile", str(report / "single.log")],
                       check=True, timeout=150)
        if not load(result)["success"] or not all((report / name).is_file() for name in ("menu.png", "single.png")):
            raise RuntimeError("Single-player menu or gameplay verification failed")
    if mode == "il2cpp":
        player = Path(commands[0][0])
        hashes = {binary.name: sha256(binary) for binary in (player, player.parent / "GameAssembly.dll")}
        save(report / "player-build.json", {"backend": "IL2CPP", "target": "StandaloneWindows64", "sha256": hashes})
    shutil.copyfile(unity_grid.DATA / "grid.scenario.json", output / "grid.scenario.json")
    subprocess.run(["dotnet", "build", str(unity_grid.RUNNER), "-c", "Release", "-p:RestoreLockedMode=true"], cwd=ROOT, check=True)
    metal = mode == "macos" or (mode == "editor" and platform.system() == "Darwin")
    manifest = start(run_id, dynamic_ports=True, room_evidence=True)
    try:
        config = load(manifest.parent / "deployment.json")
        ports = {s["serviceId"]: s["clientPort"] for s in config["services"] if s["role"] == "gateway"}
        play_pair(commands, report, ports, "-force-metal" if metal else "-force-d3d11")
    finally:
        shutdown = stop(manifest)
    check_service_logs(manifest.parent, load(manifest)["services"])
    compare_duels(output, manifest, (mode,), shutdown)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", default=new_id())
    parser.add_argument("--clients", choices=["editor", "il2cpp", "macos"], default="il2cpp")
    parser.add_argument("--built-player", type=Path, help="Reuse an already built Windows .exe or macOS .app.")
    args = parser.parse_args()
    verify(args.run_id, args.clients, args.built_player)
