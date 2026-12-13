"""Build and run the PhysicsSandbox single-player and four arena clients on Windows x64 or Apple Silicon."""
import argparse
from pathlib import Path
import platform
import plistlib
import shutil
import subprocess
import sys
import time

from local_run import ROOT, RESULTS, check_service_logs, load, new_id, run_path, save
from player_baseline import player_baseline
from start_local import start
from stop_local import stop

sys.path.insert(0, str(ROOT / "scripts"))
import unity_physics
from unity_packages import copy_verification_project, verification_workspace
from verify_unity_players import run_unity, sha256


def play_arena(player, report, ports, graphics, benchmark=False):
    clients = []
    try:
        for number in range(4):
            gateway = "gateway-1" if number % 2 == 0 else "gateway-2"
            args = [str(player), graphics, "-screen-fullscreen", "0", "-screen-width", "900",
                    "-screen-height", "600", "-arenaClient", str(number), "-sandboxOutput", str(report),
                    "-arenaPort", str(ports[gateway]), "-logFile", str(report / f"arena-{number}.log")]
            if benchmark:
                args.extend(["-arenaBenchmark", "yes"])
            clients.append(subprocess.Popen(args, cwd=ROOT))
        deadline = time.monotonic() + (360 if benchmark else 240)
        while any(client.poll() is None for client in clients):
            if any(client.poll() not in (0, None) for client in clients) or time.monotonic() >= deadline:
                raise RuntimeError(f"Arena clients did not finish; see {report}")
            time.sleep(.25)
        seats = [int((report / f"passed{i}").read_text()) for i in range(4)]
        if sorted(seats) != list(range(4)) or any(client.returncode for client in clients):
            raise RuntimeError("Four distinct seats must finish the arena scenario")
        frames = []
        for i in range(4):
            lines = (report / f"frames-{i}.txt").read_text().splitlines()
            frames.append({int(tick): (int(count), digest) for tick, count, digest in (line.split() for line in lines)})
        common = sorted(set.intersection(*(set(peer) for peer in frames)))
        if not common or not any(frames[0][tick][0] > 0 for tick in common):
            raise RuntimeError("No shared snapshot with neutral bodies after the first drop")
        for tick in common:
            if len({peer[tick] for peer in frames}) != 1:
                raise RuntimeError(f"Clients disagree on the complete arena snapshot at tick {tick}")
        return {"seats": seats, "commonFrames": len(common), "firstTick": common[0], "lastTick": common[-1],
                "lastWorldSha256": frames[0][common[-1]][1], "winnerSeat": seats[0], "reconnectedClient": 3}
    finally:
        for client in clients:
            if client.poll() is None:
                client.kill()
            client.wait()


def verify(run_id, built_player, benchmark=False):
    system, machine = platform.system(), platform.machine().lower()
    mac = (system, machine) == ("Darwin", "arm64")
    if not mac and (system, machine) not in (("Windows", "amd64"), ("Windows", "x86_64")):
        raise ValueError("Run on Windows x64 or an Apple Silicon Mac.")
    graphics = "-force-metal" if mac else "-force-d3d11"
    report = RESULTS / run_path(run_id).name
    report.mkdir(parents=True, exist_ok=False)
    if built_player:
        app = built_player.resolve(strict=True)
    else:
        unity_physics.prepare()
        workspace = verification_workspace(report)
        project = copy_verification_project(unity_physics.PROJECT, workspace)
        app = workspace / "player" / ("PhysicsSandbox.app" if mac else "PhysicsSandbox.exe")
        methods = "AiNative.Examples.PhysicsPlay.Editor."
        run_unity(project, report, "content", methods + "SandboxContent.BuildContent", app)
        run_unity(project, report, "build", methods + ("PhysicsPlayerBuild.MacIl2Cpp" if mac else "PhysicsPlayerBuild.Il2Cpp"), app)
    if mac:
        contents = app / "Contents"
        with (contents / "Info.plist").open("rb") as stream:
            player = contents / "MacOS" / plistlib.load(stream)["CFBundleExecutable"]
        binaries = [player, contents / "Frameworks/GameAssembly.dylib", next((contents / "PlugIns").rglob("libainative_jolt.dylib"))]
        for binary in binaries:
            if subprocess.check_output(["lipo", "-archs", str(binary)], text=True).strip() != "arm64":
                raise RuntimeError(f"Expected arm64: {binary}")
    else:
        player = app
        data = player.with_name(player.stem + "_Data")
        bridge, = (data / "Plugins").rglob("ainative_jolt.dll")
        if sha256(bridge) != load(data / "StreamingAssets/native-build.json")["binaryHash"]:
            raise RuntimeError("Deployed Jolt bridge differs from the Player manifest")
        binaries = [player, player.parent / "GameAssembly.dll", bridge]
        for binary in binaries:
            with binary.open("rb") as stream:
                stream.seek(0x3c)
                stream.seek(int.from_bytes(stream.read(4), "little"))
                if stream.read(6) != b"PE\0\0\x64\x86":
                    raise RuntimeError(f"Expected Windows x64: {binary}")
    subprocess.run([str(player), graphics, "-screen-fullscreen", "0", "-screen-width", "900", "-screen-height", "600",
                    "-playerSmokeResult", str(report / "single.json"), "-logFile", str(report / "single.log")],
                   cwd=ROOT, check=True, timeout=120)
    single = load(report / "single.json")
    if (not single["success"] or single["players"] != 4 or single["tick"] < 300 or
            not 1 <= single["neutrals"] <= 12 or single["worldsAfterDisconnect"] != 0):
        raise RuntimeError(f"Offline arena check failed: {single}")
    manifest = start(run_id, dynamic_ports=True, game="physics-sandbox", arena_benchmark=benchmark)
    try:
        ports = {s["serviceId"]: s["clientPort"] for s in load(manifest.parent / "deployment.json")["services"] if s["role"] == "gateway"}
        match = play_arena(player, report, ports, graphics, benchmark)
    finally:
        stop(manifest)
    check_service_logs(manifest.parent, load(manifest)["services"])
    if benchmark:
        player_baseline(report)
        for trace in manifest.parent.glob("authority-*.csv"):
            shutil.copyfile(trace, report / trace.name)
    multiplayer_logs = [f"arena-{i}.log" for i in range(4)]
    for log in ["single.log", *multiplayer_logs]:
        lines = (report / log).read_text(encoding="utf-8", errors="replace").splitlines()
        if any("Exception:" in line or "DllNotFoundException" in line for line in lines):
            raise RuntimeError(f"Runtime error in {log}")
    for name in ("single.png", "arena.png"):
        if (report / name).read_bytes()[:8] != b"\x89PNG\r\n\x1a\n":
            raise RuntimeError(f"Missing screenshot: {name}")
    save(report / "summary.json", {"app": str(app), "backend": "IL2CPP", "graphics": "Metal" if mac else "Direct3D11",
         "architecture": "arm64" if mac else "x64",
         "sha256": {p.name: sha256(p) for p in binaries}, "single": single,
         "arena": match, "arenaBenchmark": benchmark, "playerTimings": benchmark,
         "services": load(manifest)["state"]})
    print(report / "summary.json")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", default=new_id())
    parser.add_argument("--built-player", type=Path, help="Verify an existing IL2CPP .exe or .app.")
    parser.add_argument("--arena", action="store_true", help="verify four arena players (the default)")
    parser.add_argument("--arena-benchmark", action="store_true", help="measure 20 jumps on each of four arena players")
    args = parser.parse_args()
    verify(args.run_id, args.built_player, args.arena_benchmark)
