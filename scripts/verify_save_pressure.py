"""Bounded macOS CPU or memory-copy bursts during the 64-point save acceptance probe."""
import argparse
from contextlib import suppress
import csv
import json
import os
from pathlib import Path
import subprocess
import sys
import time

from save_release import digest, player_binaries, player_report
from verify_save_maintenance import measurements, stats
from verify_save_player import TARGET, profile_root


MS = 1_000_000
WORKER = Path(__file__).with_name("save_pressure_worker.py")


def schedule(mode, workers, width, period, count, qos="inherit", copies=0):
    if copies < 0 or (mode != "copy" and copies):
        raise ValueError("A fixed copy count requires copy mode")
    if qos not in ("inherit", "utility") or mode == "idle" and qos != "inherit":
        raise ValueError("QoS applies to workers only")
    if mode not in ("idle", "cpu", "copy") or not 0 <= workers <= 48 or (mode == "idle") != (workers == 0):
        raise ValueError("Use zero workers for idle or 1–48 for cpu/copy")
    if not (100 <= width <= 1000 and period >= 2 * width and 1 <= count <= 20
            and (count - 1) * period + width <= 18000):
        raise ValueError("Use 1–20 bursts of 100–1000 ms, at most 50% duty and 18 s total span")
    return dict(mode=mode, qos=qos, copiesPerWorker=copies, workers=workers, burstMs=width, periodMs=period, bursts=count)


def worker_classes(plan, workers):
    classes = sorted({w["qos"] for w in workers})
    if plan["qos"] == "utility" and classes != [0x11]:
        raise ValueError("Unexpected worker QoS")
    return classes


def windows(plan, start, traces):
    width = plan["burstMs"] * MS
    if len(traces) != plan["workers"] or any(len(x) != plan["bursts"] for x in traces):
        raise ValueError("Missing worker or burst")
    result = []
    for i in range(plan["bursts"]):
        due = start + i * plan["periodMs"] * MS
        workers = [trace[i] for trace in traces]
        limit = plan["copiesPerWorker"]
        for begin, end, cpu, copies in workers:
            if limit and (copies != limit or end > due + width):
                raise ValueError("Fixed work not completed within the burst budget")
            if not (due <= begin < end and (limit or begin < due + width <= end) and 0 < cpu <= end - begin + MS and
                    (copies > 0 if plan["mode"] == "copy" else copies == 0)):
                raise ValueError("Missed burst or invalid worker counters")
        if workers:
            starts, ends, cpus, copies = zip(*workers)
        else:
            starts, ends, cpus, copies = [due], [due + width], [0], [0]
        if max(starts) >= min(ends) or max(starts) > due + width // 2 or max(ends) > due + width * 2:
            raise ValueError("Load workers failed to overlap or overran their interval")
        result.append(dict(number=i + 1, dueNs=due, firstNs=min(starts), lastNs=max(ends),
                           commonStartNs=max(starts), commonEndNs=min(ends), cpuMs=sum(cpus) / MS,
                           copies=sum(copies)))
    return result


def analyze(lines, product, bursts):
    markers = [line for line in lines if line.startswith("SAVE_")]
    cycles = [line for line in markers if not line.startswith("SAVE_PRESSURE ")]
    summary = measurements(cycles, product, pressure=True)
    if len(markers) != 805:
        raise ValueError("Expected 400 measured pairs after warmup")
    rows = []
    covered = set()
    for index in range(400):
        cycle, detail = markers[3 + index * 2:5 + index * 2]
        if cycle != cycles[3 + index] or not detail.startswith("SAVE_PRESSURE "):
            raise ValueError("Missing pressure trace")
        rev, begin, entered, blocks, before, published, exit_ns, end, cpu, gc = map(int, detail.split()[1:])
        duration = float(cycle.split()[2])
        store = exit_ns - entered
        if (rev != index + 12 or not 0 < begin <= entered <= blocks <= before <= published <= exit_ns <= end
                or (rows and begin < rows[-1]["endNs"]) or not 0 < cpu <= store + MS or gc < 0
                or not store - 1000 <= duration * MS <= end - begin + 1000):
            raise ValueError(f"Invalid phase timing at revision {rev}")
        hits = [b["number"] for b in bursts if entered < b["commonEndNs"] and exit_ns > b["commonStartNs"]]
        covered.update(hits)
        rows.append(dict(revision=rev, beginNs=begin, enteredNs=entered, blocksNs=blocks, beforeNs=before,
                         publishedNs=published, exitNs=exit_ns, endNs=end, cpuNs=cpu, collections=gc,
                         publishMs=duration, objects=int(cycle.split()[3]), storeMs=store / MS,
                         burst=hits[0] if hits else 0, lastBurst=hits[-1] if hits else 0))
    if not bursts or bursts[0]["firstNs"] < rows[0]["beginNs"] or bursts[-1]["lastNs"] > rows[-1]["endNs"]:
        raise ValueError("Pressure windows outside measured workload")
    if covered != {b["number"] for b in bursts}:
        raise ValueError("Not every burst overlapped a store call")
    summary["overlapping"] = stats([r["publishMs"] for r in rows if r["burst"]])
    summary["over250Revisions"] = [r["revision"] for r in rows if r["publishMs"] > 250]
    return rows, summary


def launch(binary, log, plan):
    children = []
    args = [sys.executable, "-S", str(WORKER), plan["mode"], plan["qos"], str(plan["burstMs"] * MS),
            str(plan["periodMs"] * MS), str(plan["bursts"]), str(plan["copiesPerWorker"])]
    player = None
    try:
        for _ in range(plan["workers"]):
            children.append(subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True))
        player = subprocess.Popen([binary, "-batchmode", "-logFile", log], stdout=subprocess.DEVNULL,
                                  env=dict(os.environ, AINATIVE_SAVE_PHASE="pressure"))
        deadline = time.monotonic() + 60
        while not log.exists() or b"SAVE_CYCLE 11 " not in log.read_bytes():
            if player.poll() is not None or time.monotonic() > deadline:
                raise RuntimeError("Pressure Player did not finish warmup")
            time.sleep(.02)
        start = time.monotonic_ns() + 500 * MS
        for child in children:
            print(start, file=child.stdin, flush=True)
        # A single timer avoids coalescing individual Utility timers by different amounts.
        for i in range(plan["bursts"]):
            due = start + i * plan["periodMs"] * MS
            time.sleep(max(0, due - time.monotonic_ns()) / 1e9)
            if player.poll() is not None:
                raise RuntimeError("Player exited before scheduled burst")
            for child in children:
                print(due, file=child.stdin, flush=True)
        if player.wait(timeout=120):
            raise RuntimeError("Pressure Player failed")
        traces = []
        for child in children:
            output, _ = child.communicate(timeout=3)
            if child.returncode:
                raise RuntimeError("Pressure worker failed")
            traces.append(json.loads(output))
        return start, traces
    finally:
        processes = children + ([player] if player else [])
        for process in processes:
            if process.poll() is None:
                process.kill()
        for process in processes:
            process.wait()
        for child in children:
            # A failed signal flush can leave the same broken pipe buffered on close.
            with suppress(BrokenPipeError):
                child.stdin.close()
            child.stdout.close()


def run(project, output, plan, runs):
    if TARGET != "macos-arm64" or (project / "framework.txt").is_file() or not 1 <= runs <= 10:
        raise ValueError("Use a full Apple Silicon project and 1–10 runs")
    report = player_report(project, target=TARGET)
    product = report["isolation"]["acceptance"]
    sentinel = profile_root(product) / "saves/game"
    modified = sentinel.stat().st_mtime_ns
    folder = project / "TestResults/acceptance"
    binary, assembly = player_binaries(folder, TARGET)
    identity = json.loads((folder / "build.json").read_bytes())

    worker_hash = digest(WORKER)

    def check():
        if digest(WORKER) != worker_hash:
            raise ValueError("Load generator changed during measurement")
        if digest(binary) != identity["executable"] or digest(assembly) != identity["assembly"]:
            raise ValueError("Changed Player")
        if (sentinel.read_bytes() != product.encode() or os.access(sentinel, os.W_OK)
                or sentinel.stat().st_mtime_ns != modified):
            raise ValueError("Ordinary save root isolation failed")

    output.mkdir(parents=True, exist_ok=False)
    results = []
    for i in range(1, runs + 1):
        log = output / f"run-{i}.log"
        check()
        start, workers = launch(binary, log, plan)
        check()
        counters = output / f"workers-{i}.json"
        counters.write_text(json.dumps(dict(plan=plan, startNs=start, workers=workers)) + "\n")
        classes = worker_classes(plan, workers)
        bursts = windows(plan, start, [w["trace"] for w in workers])
        rows, summary = analyze(log.read_text(errors="replace").splitlines(), product, bursts)
        table = output / f"run-{i}.csv"
        with table.open("w", newline="") as stream:
            writer = csv.DictWriter(stream, fieldnames=list(rows[0]), lineterminator="\n")
            writer.writeheader()
            writer.writerows(rows)
        results.append(dict(run=i, logSha256=digest(log), csvSha256=digest(table),
                            workersSha256=digest(counters), qosClasses=classes, windows=bursts, **summary))
        print(i, summary["all"], flush=True)
    evidence = dict(build=identity, inputs=report["inputs"], plan=plan, workerSha256=worker_hash, runs=results)
    (output / "summary.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--mode", choices=["idle", "cpu", "copy"], required=True)
    parser.add_argument("--qos", choices=["inherit", "utility"], default="inherit")
    parser.add_argument("--workers", type=int, default=0)
    parser.add_argument("--copies-per-worker", type=int, default=0,
                        help="2 MiB copies per worker per burst. Zero runs for the full burst duration.")
    parser.add_argument("--burst-ms", type=int, default=500)
    parser.add_argument("--period-ms", type=int, default=1500)
    parser.add_argument("--bursts", type=int, default=12)
    parser.add_argument("--runs", type=int, default=3)
    args = parser.parse_args()
    plan = schedule(args.mode, args.workers, args.burst_ms, args.period_ms, args.bursts, args.qos, args.copies_per_worker)
    run(args.project.resolve(), args.output.resolve(), plan, args.runs)
