"""Run the one-hour, single-process 64-point save workload on Apple Silicon."""
import argparse
import csv
import ctypes
import json
import math
import os
from pathlib import Path
import re
import statistics
import subprocess
import time

from save_release import digest, player_binaries, player_report
from verify_save_maintenance import stats
from verify_save_player import TARGET, profile_root


def monitor(process, path):
    # Darwin sys/resource.h, rusage_info_v0. The first 16 bytes are the process UUID.
    usage = (ctypes.c_uint64 * 12)()
    read = ctypes.CDLL(None, use_errno=True).proc_pid_rusage
    started = time.monotonic()
    with path.open("x", newline="", buffering=1) as stream:
        writer = csv.writer(stream, lineterminator="\n")
        writer.writerow(("unixMs", "activeMs", "rssBytes", "footprintBytes"))
        while process.poll() is None:
            if read(process.pid, 0, ctypes.byref(usage)) != 0:
                if process.poll() is not None:
                    break
                raise OSError(ctypes.get_errno(), "proc_pid_rusage")
            elapsed = time.monotonic() - started
            if elapsed > 4260:
                raise subprocess.TimeoutExpired(process.args, elapsed)
            writer.writerow((time.time_ns() // 1000000, round(elapsed * 1000), usage[8], usage[9]))
            time.sleep(1)
    if process.returncode:
        raise subprocess.CalledProcessError(process.returncode, process.args)


def run(project, output):
    if TARGET != "macos-arm64" or (project / "framework.txt").is_file():
        raise ValueError("Use a full generated Apple Silicon project")
    report = player_report(project, target=TARGET)
    product = report["isolation"]["acceptance"]
    sentinel = profile_root(product) / "saves/game"
    modified = sentinel.stat().st_mtime_ns
    folder = project / "TestResults/acceptance"
    binary, assembly = player_binaries(folder, TARGET)
    identity = json.loads((folder / "build.json").read_bytes())

    def verify():
        if digest(binary) != identity["executable"] or digest(assembly) != identity["assembly"]:
            raise ValueError("Changed acceptance Player")
        if (sentinel.read_bytes() != product.encode() or sentinel.stat().st_mtime_ns != modified or
                os.access(sentinel, os.W_OK)):
            raise ValueError("Player save root isolation failed")

    verify()
    output.mkdir(parents=True, exist_ok=False)
    log = output / "soak.log"
    memory = output / "process.csv"
    with subprocess.Popen([binary, "-batchmode", "-logFile", log],
                          env=dict(os.environ, AINATIVE_SAVE_PHASE="soak")) as process:
        print("Started", product, process.pid, flush=True)
        try:
            monitor(process, memory)
        finally:
            if process.poll() is None:
                process.kill()
    verify()
    record = dict(build=identity, inputs=report["inputs"], pid=process.pid, exit=process.returncode,
                  logSha256=digest(log), processSha256=digest(memory))
    (output / "run.json").write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
    analyze(output)


def parse_log(lines, product):
    markers = [line for line in lines if line.startswith("SAVE_")]
    if (markers[:2] != ["SAVE_CODEC_OK", f"SAVE_ROOT {product} saves/acceptance"] or
            len(markers) < 26 or markers[-1] != "SAVE_OK soak"):
        raise ValueError("Incomplete soak log or wrong Player")
    start, epoch, folder = markers[3].split()
    if start != "SAVE_SOAK" or not re.fullmatch("[a-f0-9]{32}", folder):
        raise ValueError("Invalid measurement start")
    rows = []
    previous = elapsed = written = 0
    for i, line in enumerate([markers[2], *markers[4:-2:2]]):
        tag, revision, duration, objects = line.split()
        duration, objects = float(duration), int(objects)
        if (tag != "SAVE_CYCLE" or int(revision) != i + 11 or not math.isfinite(duration)
                or duration <= 0 or objects <= 0):
            raise ValueError("Invalid publish observation")
        if i:
            maintenance = i % 10 == 0
            if (maintenance and objects >= previous) or (not maintenance and objects <= previous):
                raise ValueError("Unexpected reclamation at " + revision)
            tag, actual, *data = markers[3 + 2 * i].split()
            ms, used, heap, allocated, collections, size = map(int, data)
            if (tag != "SAVE_MEMORY" or actual != revision or ms <= elapsed or size <= written
                    or duration > ms - elapsed + 1  # Stopwatch totals are truncated to whole milliseconds.
                    or not 0 < used <= heap or allocated <= 0 or collections < 0):
                raise ValueError("Invalid memory observation at " + revision)
            rows.append(dict(revision=int(revision), elapsedMs=ms, publishMs=duration, objects=objects,
                             managedBytes=used, heapBytes=heap, unityBytes=allocated,
                             collections=collections, writtenBytes=size))
            elapsed, written = ms, size
        previous = objects
    n = len(rows)
    if (len(markers) != 6 + 2 * n or n % 10 or markers[-2] != f"SAVE_MAINTENANCE 64 262144 10 {n}"
            or elapsed < 3600000 or (n > 10 and rows[-11]["elapsedMs"] >= 3600000)):
        raise ValueError("Missing full hour or wrong cycle count")
    return int(epoch), folder, rows


def memory_stats(rows, field):
    values = sorted(row[field] for row in rows)
    return dict(min=values[0], median=statistics.median(values),
                p95=values[math.ceil(len(values) * .95) - 1], max=values[-1])


def window(commits, process):
    if not commits or not process:
        raise ValueError("Empty observation window")
    normal = [r["publishMs"] for r in commits if (r["revision"] - 1) % 10]
    due = [r["publishMs"] for r in commits if not (r["revision"] - 1) % 10]
    if not normal or not due:
        raise ValueError("Missing ordinary or maintenance samples")
    metrics = {key: memory_stats(commits, key) for key in ("managedBytes", "heapBytes", "unityBytes")}
    for key in ("rssBytes", "footprintBytes"):
        metrics[key] = memory_stats(process, key)
    return dict(all=stats(normal + due), maintenance=stats(due), ordinary=stats(normal),
                memorySamples=len(process), **metrics)


def summarize(rows, observations, epoch):
    # Use the same wall-clock anchor for both streams. Reject suspend and broken sampling.
    end = rows[-1]["elapsedMs"]
    process = [r for r in observations if 0 <= r["unixMs"] - epoch <= end]
    if (not process or process[0]["unixMs"] - epoch > 3000 or epoch + end - process[-1]["unixMs"] > 3000
            or any(min(r["rssBytes"], r["footprintBytes"]) <= 0 for r in process)):
        raise ValueError("Incomplete process memory data")
    for prev, cur in zip(process, process[1:]):
        if not 0 < cur["unixMs"] - prev["unixMs"] <= 3000 or cur["activeMs"] <= prev["activeMs"]:
            raise ValueError("Interrupted process sampling")
    active = process[-1]["activeMs"] - process[0]["activeMs"]
    if abs(active - (process[-1]["unixMs"] - process[0]["unixMs"])) > 3000:
        raise ValueError("System slept or clock changed")
    windows = []
    for i in range(6):
        start = i * 600000
        stop = start + 600000 if i < 5 else end + 1
        commits = [r for r in rows if start <= r["elapsedMs"] < stop]
        samples = [r for r in process if start <= r["unixMs"] - epoch < stop]
        windows.append(window(commits, samples))
    return dict(startUnixMs=epoch, elapsedMs=end, writtenBytes=rows[-1]["writtenBytes"],
                maxSampleGapMs=max(b["unixMs"] - a["unixMs"] for a, b in zip(process, process[1:])),
                overall=window(rows, process), tenMinuteWindows=windows)


def analyze(output):
    run = json.loads((output / "run.json").read_bytes())
    log, memory = output / "soak.log", output / "process.csv"
    if run["exit"] or digest(log) != run["logSha256"] or digest(memory) != run["processSha256"]:
        raise ValueError("Failed run or changed evidence")
    epoch, folder, rows = parse_log(log.read_text(errors="replace").splitlines(), run["build"]["product"])
    with memory.open() as stream:
        observations = [{k: int(v) for k, v in r.items()} for r in csv.DictReader(stream)]
    summary = summarize(rows, observations, epoch)
    samples = output / "commits.csv"
    with samples.open("w", newline="") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]), lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
    summary.update(run, profileFolder=folder, commitsSha256=digest(samples))
    (output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary["overall"], indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    run(args.project.resolve(), args.output.resolve())
