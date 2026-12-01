"""Aggregate the paired workload's raw samples using nearest-rank percentiles."""
import argparse
from collections import Counter, defaultdict
import json
import math
from pathlib import Path
from statistics import mean


def quantiles(values):
    values = sorted(values)
    result = {"n": len(values)}
    for p in (50, 95, 99):
        result[f"p{p}"] = round(values[math.ceil(len(values) * p / 100) - 1], 4) if values else None
    return result


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


def aggregate(runs):
    streams = defaultdict(list)
    operations = defaultdict(list)
    role_samples = defaultdict(list)
    stage_counts = defaultdict(Counter)
    fairness = defaultdict(list)
    attempts = Counter()
    for grid, tls in runs:
        for phase in grid["phases"]:
            for stream in phase["streams"]:
                streams[str(phase["rooms"])].append(stream)
                streams["all"].append(stream)
                streams["slow" if stream["readDelayMs"] else "normal"].append(stream)
        for op, samples in grid["operationSamplesMs"].items():
            operations[op].extend(samples)
        for recovery in grid["recoveries"]:
            actual = sum(recovery["waits"])
            total = recovery["disconnectToPlayableMs"]
            operations["actualBackoff"].append(actual)
            operations["disconnectToPlayable"].append(total)
            operations["outsideBackoff"].append(total - actual)
            attempts[recovery["attempts"]] += 1
        for name, role in grid["roles"].items():
            role_samples[name].append(role)
            for stage, counts in role["stages"].items():
                bounds = role["bucketUpperMs"] + [float("inf")]
                stage_counts[stage].update(dict(zip(bounds, counts)))
        for row in tls["rounds"]:
            fairness[str(row["bodySize"])].append(row)

    def queries(rows):
        counters = {key: sum(s[key] for s in rows) for key in ("planned", "sent", "unsent", "busy",
                    "missedSchedule", "closed", "failed", "protocolFailed", "timedOut")}
        counters["rejected"] = sum(sum(s["rejected"].values()) for s in rows)
        counters["success"] = sum(len(s["latencyMs"]) for s in rows)
        if counters["planned"] != sum(counters[k] for k in ("success", "unsent", "failed", "timedOut", "rejected")):
            raise ValueError("unaccounted query")
        for key in ("requestFrameBytes", "latencyMs", "scheduleToReplyMs"):
            samples = [v for s in rows for v in s[key]]
            counters[key] = quantiles(samples)
            if key == "requestFrameBytes":
                if len(samples) != counters["sent"]:
                    raise ValueError("missing frame size")
                counters["meanRequestBytes"] = round(mean(samples), 3)
        return counters

    stages = {}
    for name, histogram in stage_counts.items():
        total = sum(histogram.values())
        stats = {"n": total}
        for p in (50, 95, 99):
            count = 0
            for upper, n in sorted(histogram.items()):
                count += n
                if count >= math.ceil(total * p / 100):
                    stats[f"p{p}UpperMs"] = upper if math.isfinite(upper) else ">1000"
                    break
        stages[name] = stats
    resources = {}
    for name, rows in role_samples.items():
        resources[name] = {k: round(mean(row[k] for row in rows), 2) for k in
                           ("cpuMs", "elapsedMs", "framedBytesSent", "allocatedBytes", "initialWorkingSetBytes",
                            "workingSetBytes", "initialThreads", "threads")}
        resources[name]["totalCollections"] = list(map(sum, zip(*(r["collections"] for r in rows))))
    tls = {size: {"rounds": len(rows), "controlPosition": sorted({r["controlIndex"] + 1 for r in rows}),
                  "sparsePosition": sorted({r["sparseIndex"] + 1 for r in rows}),
                  "offered": sum(r["offered"] for r in rows), "admitted": sum(r["admitted"] for r in rows)}
           for size, rows in fairness.items()}
    return {"queries": {k: queries(v) for k, v in streams.items()},
            "operationsMs": {k: quantiles(v) for k, v in operations.items()}, "recoveryAttempts": dict(attempts),
            "meanPerRole": resources, "stageBuckets": stages, "fixedBodyTls": tls}


def client_startup(root, probe):
    directory = root / (probe + "-followup")
    runs = read(directory / "manifest.json")["runs"]
    groups = defaultdict(lambda: defaultdict(list))
    statuses = {}
    for run in runs:
        name = run["directory"]
        statuses[name] = run["exitCode"]
        if run["exitCode"]:
            continue
        rows = read(directory / name / (probe + "-timing.json"))["measurements"]
        expected = 18 if probe == "login" else 54
        if len(rows) != expected:
            raise ValueError(f"incomplete {probe} probe: {name}")
        for row in rows:
            repeat = row["login"] if probe == "login" else row["game"]
            key = "/".join((run["version"], row.get("operation", "Login"), "first" if repeat == 0 else "repeat"))
            for stage, ms in row.items():
                if stage.endswith("Ms"):
                    groups[key][stage].append(ms)
    expected_runs = {f"pair-{pair:02}-{version}" for pair in range(1, 5) for version in ("json", "protobuf")}
    if len(runs) != len(expected_runs) or statuses.keys() != expected_runs or any(statuses.values()):
        raise ValueError(f"incomplete {probe} comparison: see individual run evidence")
    return {name: {k: quantiles(v) for k, v in stages.items()} for name, stages in groups.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    root = args.output
    manifest = read(root / "manifest.json")
    samples = defaultdict(list)
    summary = {"failedRuns": [], "byRun": {}, "byVersion": {}}
    expected = {(pair, label) for pair in range(1, manifest["plannedPairs"] + 1) for label in manifest["versions"]}
    seen = set()
    for run in manifest["runs"]:
        key = (run["pair"], run["version"])
        if key not in expected or key in seen:
            raise ValueError(f"unexpected or duplicate run: {key}")
        seen.add(key)
        name = run["directory"]
        if run["exitCode"] != 0:
            summary["failedRuns"].append(name)
            continue
        row = tuple(read(root / name / f"s5-{kind}.json")["measurements"] for kind in ("grid-load", "transport"))
        if row[0]["phase"] != "completed" or len(row[0]["recoveries"]) != 4:
            raise ValueError(f"incomplete run: {name}")
        samples[run["pair"]].append((run["version"], row))
        details = aggregate([row])
        summary["byRun"][name] = {"queries": details["queries"]["all"],
                                  "normalLatencyMs": details["queries"]["normal"]["latencyMs"],
                                  "recoveryMs": details["operationsMs"]["disconnectToPlayable"]}
    summary["missingRuns"] = sorted(expected - seen)
    complete = [pair for pair, group in samples.items() if len(group) == len(manifest["versions"])]
    summary["completePairs"] = sorted(complete)
    summary["byVersion"] = {version: aggregate([row for pair in complete for label, row in samples[pair]
                                                if label == version]) for version in manifest["versions"]} if complete else {}
    for probe in ("login", "room"):
        if (root / (probe + "-followup")).exists():
            summary[probe + "FollowupMs"] = client_startup(root, probe)
    (root / "summary.json").write_bytes((json.dumps(summary, indent=2) + "\n").encode("utf-8"))
    if len(complete) != manifest["plannedPairs"]:
        raise SystemExit("Incomplete comparison. Only complete pairs are included in byVersion.")


if __name__ == "__main__":
    main()
