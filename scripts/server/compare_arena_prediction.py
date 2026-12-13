"""Summarize one or compare two four-Player --arena-benchmark reports against authority traces."""
import argparse
import csv
import json
import math
from pathlib import Path
from statistics import median
from player_baseline import player_baseline


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        yield from csv.DictReader(stream)


def stats(values):
    values = sorted(values)
    if not values:
        raise ValueError("Missing measurement samples")
    return {"n": len(values), "median": median(values), "p95": values[math.ceil(.95 * len(values)) - 1],
            "p99": values[math.ceil(.99 * len(values)) - 1]}


def position(row):
    return tuple(float(row[axis]) for axis in ("x", "y", "z"))


def summarize(report):
    summary = json.loads((report / "summary.json").read_text())
    authority = {}
    replayed = 0
    room_ids = set()
    # 在常规玩法和重连检查恢复前，以最后一次采样的渲染帧为结束点。
    benchmark_end = max(int(r["tick"]) for seat in range(4) for r in rows(report / f"bench-{seat}.csv"))
    for trace in report.glob("authority-*.csv"):
        for row in rows(trace):
            room_ids.add(row["room"])
            tick = int(row["tick"])
            # 同一个 Tick 最后出现的记录包含服务端后续的全部修订。
            authority[int(row["seat"]), tick] = position(row)
            if tick <= benchmark_end:
                replayed = max(replayed, int(row["replayed"]))
    if len(room_ids) != 1:
        raise ValueError(f"Expected one authoritative match in {report}, found {len(room_ids)}")
    result = {"sha256": summary["sha256"], "arena": summary["arena"], "replayedSteps": replayed, "profiles": {}}
    if summary.get("playerTimings") or any(report.glob("timing-*.csv")):
        result["players"] = player_baseline(report)
    for profile, seats in {"LAN": [0, 3], "up60_down80": [1], "down350_jitter30": [2]}.items():
        events = [r for seat in seats for r in rows(report / f"bench-{seat}.csv")]
        jumps = [float(r["value"]) for r in events if r["kind"] == "jump_ms"]
        cpu = [float(r["value"]) for r in events if r["kind"] == "cpu_ms"]
        full = [float(r["value"]) for r in events if r["kind"] == "cpu_ms" and int(r["neutral"]) == 60]
        first, peaks = {}, {}
        first_at_target = 0
        for seat in seats:
            for row in rows(report / f"forecast-{seat}.csv"):
                key = seat, int(row["trial"])
                error = math.dist(position(row), authority[seat, int(row["tick"])]) * 1000
                if key not in first:
                    first[key] = error
                    if int(row["tick"]) == int(row["target"]):
                        first_at_target += 1
                peaks[key] = max(peaks.get(key, 0), error)
        applied = [r for r in events if r["kind"] == "authority"]
        if len(first) != 20 * len(seats) or len(first) != len(jumps) or len(jumps) != len(applied):
            raise ValueError(f"Incomplete jump/pose/authority samples for {profile}: {len(jumps)}, {len(first)}, {len(applied)}")
        result["profiles"][profile] = {"jumpMs": stats(jumps), "firstPoseErrorMm": stats(first.values()),
            "peakPoseErrorMm": stats(peaks.values()), "predictionMsPerFrame": stats(cpu),
            "predictionMsAt60Neutrals": stats(full), "firstForecastAtTarget": first_at_target,
            "executedAtTarget": sum(int(r["tick"]) == int(r["target"]) for r in applied)}
        frames = [r for r in events if r["kind"] == "cpu_ms"]
        if "rebased" in frames[0]:
            predicted = [r for r in events if r["kind"] == "predicted_jump"]
            result["profiles"][profile]["predictionWork"] = {
                "maxStepsPerFrame": max(int(r["forward_steps"]) + int(r["replay_steps"]) for r in frames),
                "maxReplayStepsPerFrame": max(int(r["replay_steps"]) for r in frames),
                "forwardSteps": sum(int(r["forward_steps"]) for r in frames),
                "replayedSteps": sum(int(r["replay_steps"]) for r in frames),
                "forwardMs": sum(float(r["forward_ms"]) for r in frames),
                "replayMs": sum(float(r["replay_ms"]) for r in frames),
                "matchedSnapshots": sum(int(r["matched"]) for r in frames),
                "rebasedSnapshots": sum(int(r["rebased"]) for r in frames),
                "observedLocalJumps": len(predicted),
                "localJumpsAtTarget": sum(int(r["tick"]) == int(r["target"]) for r in predicted),
            }
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", type=Path)
    parser.add_argument("after", type=Path, nargs="?", help="Omit for a single-run summary.")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    comparison = summarize(args.before)
    if args.after is not None:
        comparison = {"before": comparison, "after": summarize(args.after)}
    args.output.write_bytes((json.dumps(comparison, indent=2) + "\n").encode("utf-8"))
