"""Measure 40 default maintenance cycles per process in a verified save acceptance project."""
import argparse
from datetime import datetime
import json
import math
import os
from pathlib import Path
import subprocess

from save_release import digest, player_binaries, player_report
from verify_save_player import TARGET, profile_root


def stats(durations):
    ordered = sorted(durations)
    result = {f"p{p}Ms": ordered[math.ceil(len(ordered) * p / 100) - 1] for p in (50, 95, 99)}
    return dict(samples=len(ordered), **result, maxMs=ordered[-1], over250Ms=sum(t > 250 for t in ordered))


def measurements(lines, product, *, pressure=False):
    markers = [line for line in lines if line.startswith("SAVE_")]
    phase = "pressure" if pressure else "maintenance"
    if (markers[:2] != ["SAVE_CODEC_OK", f"SAVE_ROOT {product} saves/acceptance"] or
            markers[-2:] != ["SAVE_MAINTENANCE 64 262144 10 400", "SAVE_OK " + phase] or
            len(markers) != 405):
        raise ValueError("Incomplete or unexpected maintenance run")
    ordinary, maintenance = [], []
    previous = 0
    for revision, row in enumerate(markers[2:-2], 11):
        tag, actual, elapsed, count = row.split()
        duration, objects = float(elapsed), int(count)
        if (tag != "SAVE_CYCLE" or int(actual) != revision or not math.isfinite(duration)
                or duration <= 0 or objects <= 0):
            raise ValueError("Invalid maintenance sample at revision " + str(revision))
        if revision > 11:  # Revision 11 ends the warm-up cycle and supplies the initial object count.
            due = (revision - 1) % 10 == 0
            if (due and objects >= previous) or (not due and objects <= previous):
                raise ValueError("Unexpected collection at revision " + str(revision))
            (maintenance if due else ordinary).append(duration)
        previous = objects
    return dict(ordinary=stats(ordinary), maintenance=stats(maintenance), all=stats(ordinary + maintenance))


def run(project, output):
    if (project / "framework.txt").is_file():
        raise ValueError("Use the full generated project, not an archive")
    folder = project / "TestResults/acceptance"
    report = player_report(project, target=TARGET)
    product = report["isolation"]["acceptance"]
    sentinel = profile_root(product) / "saves/game"
    if sentinel.read_bytes() != product.encode() or os.access(sentinel, os.W_OK):
        raise ValueError("Missing read-only sentinel")
    modified = sentinel.stat().st_mtime_ns
    binary, assembly = player_binaries(folder, TARGET)
    identity = json.loads((folder / "build.json").read_bytes())
    output.mkdir(parents=True, exist_ok=False)
    results = []
    for number in range(1, 4):
        if digest(binary) != identity["executable"] or digest(assembly) != identity["assembly"]:
            raise ValueError("Changed acceptance Player")
        log = output / f"run-{number}.log"
        start = datetime.now().astimezone().isoformat(timespec="seconds")
        subprocess.run([binary, "-batchmode", "-logFile", log], timeout=660, check=True,
                       env=dict(os.environ, AINATIVE_SAVE_PHASE="maintenance"))
        if (sentinel.read_bytes() != product.encode() or sentinel.stat().st_mtime_ns != modified or
                os.access(sentinel, os.W_OK)):
            raise ValueError("Player save root isolation failed")
        summary = measurements(log.read_text(errors="replace").splitlines(), product)
        results.append(dict(start=start, logSha256=digest(log), **summary))
        print(number, summary, flush=True)
    evidence = dict(target=TARGET, revision=report["revision"], assembly=identity["assembly"],
                    executable=identity["executable"], inputs=report["inputs"], points=64, bytesPerPoint=262144,
                    maintenanceInterval=10, warmup=10, runs=results)
    (output / "summary.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path, help="Full project from verify_save_player.py, including the Player")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    run(args.project.resolve(), args.output.resolve())
