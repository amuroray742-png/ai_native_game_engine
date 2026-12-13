"""Validate and summarize IL2CPP Player samples, keeping unavailable counters explicit."""
import csv
import math
from pathlib import Path
from statistics import median


def read(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        return list(csv.DictReader(stream))


def percentile(values):
    if not values:
        return None
    if any(not math.isfinite(v) or v < 0 for v in values):
        raise ValueError("Invalid Player sample")
    ordered = sorted(values)
    return {"n": len(ordered), "median": median(ordered),
            "p95": ordered[math.ceil(.95 * len(ordered)) - 1],
            "p99": ordered[math.ceil(.99 * len(ordered)) - 1], "max": ordered[-1]}


def player_baseline(report: Path):
    players = []
    for seat in range(4):
        startup, = read(report / f"startup-{seat}.csv")
        elapsed = {name: float(startup[name]) for name in ("menuMs", "lobbyMs", "connectMs", "roomMs", "syncToControlMs")}
        if any(not math.isfinite(v) or v < 0 for v in elapsed.values()):
            raise ValueError(f"Invalid startup timings for seat {seat}")
        frames = read(report / f"timing-{seat}.csv")
        if len(frames) < 2 or any(int(a["frame"]) >= int(b["frame"]) for a, b in zip(frames, frames[1:])):
            raise ValueError(f"Missing or unordered rendering frames for seat {seat}")
        benchmark = read(report / f"bench-{seat}.csv")
        expected = [int(row["tick"]) for row in benchmark if row["kind"] == "cpu_ms"]
        jumps = [int(row["trial"]) for row in benchmark if row["kind"] == "jump_ms"]
        if not expected or jumps != list(range(1, 21)) or [int(f["tick"]) for f in frames[-len(expected):]] != expected:
            raise ValueError(f"Incomplete benchmark interval for seat {seat}")
        counts = [int(row["collections"]) for row in frames]
        if min(counts) < 0 or counts != sorted(counts) or int(startup["menuAllocatedBytes"]) < 0:
            raise ValueError(f"Invalid counters for seat {seat}")
        measurement = {"seat": seat, **elapsed, "menuAllocatedBytes": int(startup["menuAllocatedBytes"]),
                       "timeToControlMs": sum(elapsed.values()),
                       "collections": int(frames[-1]["collections"]) - int(frames[0]["collections"])}
        for field in ("intervalMs", "cpuMs", "gpuMs", "gcAllocBytes", "gcPauseNs", "worlds"):
            measurement[field] = percentile([float(row[field]) for row in frames if row[field] != ""])
        if not measurement["intervalMs"] or measurement["intervalMs"]["n"] != len(frames):
            raise ValueError(f"Missing rendered frame intervals for seat {seat}")
        for field in ("managedBytes", "unityBytes"):
            values = [int(row[field]) for row in frames]
            if min(values) < 0:
                raise ValueError(f"Invalid memory counter {field}")
            measurement[field] = {"first": values[0], "peak": max(values), "last": values[-1]}
        players.append(measurement)
    return players
