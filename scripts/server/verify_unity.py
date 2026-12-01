"""Run the real Windows GridGame PlayMode clients and compare their boards with the v2 CLI."""

import argparse
import json
from pathlib import Path
import subprocess
import sys
import uuid

from local_run import RESULTS, ROOT, check_service_logs, dll, load, new_id, run_path, save
from start_local import start
from stop_local import stop

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import unity_grid


def cli(output, name, args, expected, runner=None):
    runner = runner or unity_grid.RUNNER / "bin/Release/net10.0/AiNative.Examples.Runner.dll"
    with (output / (name + ".json")).open("xb") as out, (output / (name + ".stderr")).open("xb") as err:
        subprocess.run(["dotnet", str(runner), *args], cwd=ROOT, stdout=out, stderr=err, timeout=60, check=True)
    result = json.loads((output / (name + ".json")).read_bytes())
    if result["code"] != expected:
        raise RuntimeError(f"{name}: {result['code']}")
    return result


def compare_frames(report, checkpoints):
    frames = load(report / "remote-frames.json")
    seen = {"A": [], "B": []}
    resumed = []
    for frame in frames:
        client, tick, phase = frame["client"], frame["tick"], frame["phase"]
        state = checkpoints[tick]["state"]
        units = [{"id": u["id"], "side": u["side"], **u["position"], "health": u["health"]} for u in state["units"]]
        observation = {**state, "units": units}
        pieces = [{"id": u["id"], "x": u["x"], "y": u["y"], "visible": u["health"] > 0} for u in units]
        if frame["observation"] != observation or sorted(frame["pieces"], key=lambda p: p["id"]) != pieces:
            raise RuntimeError(f"{report.name}: {client} {phase} at Tick {tick} differs from CLI")
        if phase == "resumed":
            resumed.append((client, tick))
        elif phase == ("initial" if tick == 0 else "tick"):
            seen[client].append(tick)
        else:
            raise RuntimeError(f"Unexpected frame phase {phase} for Tick {tick}")
    if any(ticks != list(checkpoints) for ticks in seen.values()) or sorted(resumed) != [("A", 1), ("B", 1)]:
        raise RuntimeError(f"Missing or duplicate frames: {seen}, resumed={resumed}")
    if not (report / "remote-resumed.png").read_bytes().startswith(b"\x89PNG\r\n\x1a\n"):
        raise RuntimeError(f"{report.name}: missing reconnect screenshot")
    return {"frames": len(frames), "resumed": resumed, "winner": checkpoints[6]["state"]["winner"]}


def verify(run_id):
    output = RESULTS / run_path(run_id).name
    if output.exists():
        raise FileExistsError(output)
    unity_grid.prepare()
    manifest = start(run_id, dynamic_ports=True, room_evidence=True)
    try:
        config = load(manifest.parent / "deployment.json")
        ports = {s["serviceId"]: s["clientPort"] for s in config["services"] if s["role"] == "gateway"}
        unity_grid.verify(output, (ports["gateway-1"], ports["gateway-2"]))
    finally:
        shutdown = stop(manifest)
    check_service_logs(manifest.parent, load(manifest)["services"])
    compare_duels(output, manifest, ("reload-on", "reload-off"), shutdown)


def compare_duels(output, manifest, reports, shutdown):
    commands = ROOT / "examples/server/GridGame/grid.duel.commands.json"
    replay = output / "duel.replay.json"
    result = cli(output, "duel-run", ["run", "--scenario", output / "grid.scenario.json", "--seed", "42",
                 "--commands", commands, "--replay-out", replay], "RunCompleted")
    cli(output, "duel-replay", ["replay", "--input", replay], "ReplayMatched")
    ticks = [c for c in result["checkpoints"] if c["result"]["kind"] == "tick"]
    checkpoints = {int(c["runtime"]["tick"]): c for c in [result["initialCheckpoint"], *ticks]}
    if (list(checkpoints) != list(range(7)) or result["accepted"] != 6 or result["rejected"] != 0
            or result["observation"]["winner"] != "A"):
        raise RuntimeError("The CLI duel did not complete the expected six commands")
    comparison = {}
    room_ids = set()
    for mode in reports:
        report = output / mode
        room_id = str(uuid.UUID((report / "remote-room.txt").read_text(encoding="utf-8-sig").strip()))
        if room_id in room_ids:
            raise RuntimeError("The two Editor runs reported the same room")
        room_ids.add(room_id)
        room, = (manifest.parent / "rooms").glob("*/" + room_id)
        trace = load(room / "network-trace.json")
        submissions = trace["submissions"]
        if (trace["failure"] is not None or trace["simulatedCommands"] != 6 or trace["trustedOperations"] != 12
                or trace["rejections"] or [s["inputSequence"] for s in submissions] != list(range(1, 7))
                or submissions[0]["playerId"] != submissions[1]["playerId"]
                or [s["connection"]["gatewayId"] for s in submissions[:2]] != ["gateway-1", "gateway-2"]):
            raise RuntimeError(f"{mode}: Worker trace does not match the completed reconnect duel")
        cli(report, "worker-replay", ["replay", "--input", room / "replay.json"], "ReplayMatched",
            dll("AiNative.Examples.GameServer"))
        compared = cli(report, "worker-compare", ["compare", "--expected", replay, "--actual", room / "replay.json"],
                       "HostTracesMatched")
        if compared["comparedCheckpoints"] != 13:
            raise RuntimeError(f"{mode}: incomplete comparison with the Worker")
        comparison[mode] = {**compare_frames(report, checkpoints), "roomId": room_id,
                            "workerCheckpoints": compared["comparedCheckpoints"]}
    save(output / "remote-summary.json", {"runId": manifest.parent.name, "comparisons": comparison, "shutdown": shutdown})
    print(f"Remote boards, reconnect snapshots and Worker replays matched the CLI. Evidence: {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", default=new_id())
    verify(parser.parse_args().run_id)
