"""Verify the opt-in arm64 IL2CPP input agent and its absence in an ordinary build."""
import argparse
import json
from pathlib import Path
import platform
import plistlib
import subprocess

from input_agent import LocalInput, drive
import unity_physics
from unity_packages import copy_verification_project, verification_workspace
from verify_unity_players import run_unity, sha256


def verify(output):
    if (platform.system(), platform.machine()) != ("Darwin", "arm64"):
        raise ValueError("Requires Apple Silicon and the Mac IL2CPP module")
    output.mkdir(parents=True, exist_ok=False)
    unity_physics.prepare()
    workspace = verification_workspace(output)
    project = copy_verification_project(unity_physics.PROJECT, workspace)
    methods = "AiNative.Examples.PhysicsPlay.Editor."
    run_unity(project, output, "content", methods + "SandboxContent.BuildContent", workspace / "unused.app")
    results = {}
    for label, method in (("acceptance", "MacIl2Cpp"), ("release", "MacRelease")):
        app = workspace / label / "Arena.app"
        run_unity(project, output, label, methods + "PhysicsPlayerBuild." + method, app)
        assembly = app / "Contents/Frameworks/GameAssembly.dylib"
        metadata, = app.rglob("global-metadata.dat")
        data = metadata.read_bytes()
        markers = {name: name.encode() in data for name in ("InputAgentDriver", "-ainativeInputSession", "VirtualDevices")}
        if label == "release" and b"InputDebugHud" in data:
            raise RuntimeError("Debug HUD in release player")
        if any(present != (label == "acceptance") for present in markers.values()):
            raise RuntimeError(f"Unexpected {label} code: {markers}")
        if subprocess.check_output(["lipo", "-archs", assembly], text=True).strip() != "arm64":
            raise RuntimeError(f"Unexpected architecture for {assembly}")
        results[label] = dict(sha256=sha256(assembly), metadata=sha256(metadata), symbols=markers)
        if label == "release":
            continue
        folder = output / "session"
        executable = app / "Contents/MacOS" / plistlib.loads((app / "Contents/Info.plist").read_bytes())["CFBundleExecutable"]
        log = output / "client.log"
        process = subprocess.Popen([executable, "-force-metal", "-screen-fullscreen", "0", "-screen-width", "1000",
                                    "-screen-height", "620", "-ainativeInputSession", folder, "-logFile", log])
        try:
            steps = json.loads((project / "Assets/PlayTests/Scripts/InputMatch.json").read_bytes())
            with (output / "responses.jsonl").open("x", encoding="utf-8") as replies:
                drive(LocalInput(folder, lambda: process.poll() is None), steps, replies)
            replies = [json.loads(row) for row in (output / "responses.jsonl").read_text(encoding="utf-8").splitlines()]
            if len(replies) != 29 or not replies[-1]["ok"] or not replies[23]["events"]:
                raise RuntimeError("Incomplete input verification")
            results[label]["requests"] = len(replies)
        finally:
            if process.poll() is None:
                process.terminate()
                process.wait(timeout=30)
        if "Exception:" in log.read_text(encoding="utf-8", errors="replace"):
            raise RuntimeError("Client exception")
    (output / "summary.json").write_text(json.dumps(results, indent=2), encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    verify(parser.parse_args().output.resolve())
