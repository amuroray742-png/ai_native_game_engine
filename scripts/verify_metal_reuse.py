"""Compare two isolated Metal Players with one SBP catalog. Run on an awake Mac."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time

from verify_assets_metal import check_metadata, check_player_log, digest
from verify_unity_assets import check_native_leaks

MODES = ("held", "reload")
SOAK_ROUNDS = 6001


def check_samples(text, mode, rounds, variants):
    lines = [line for line in text.splitlines() if line.startswith(("METAL_", "REUSE_"))]
    if (mode not in MODES or rounds < 2 or variants < 1 or len(lines) != rounds + 6 or
            lines[0] != f"METAL_BEGIN parallel=True rounds={rounds} burst=0" or
            not re.fullmatch(rf"REUSE_BEGIN {mode} \d+\.\d+\.\d+f\d+", lines[1]) or
            lines[-1] != f"REUSE_END {mode} {rounds}"):
        raise RuntimeError("Incomplete or wrong Metal comparison")
    previous = 0
    for i, line in enumerate(lines[2:-4], 1):
        step = re.fullmatch(r"REUSE_STEP (\d+) (\d+) (\d+) (\d+) (\d+) (\d+)", line)
        if not step:
            raise RuntimeError(f"Invalid sample {line}")
        number, start, end, live, warmed, allocated = map(int, step.groups())
        if (number != i or start < max(previous, (i - 1) * 1200) or end < start or
                live != int(mode == "held") or warmed != variants or allocated <= 0 or
                ((mode == "reload" or i > 1) and end - start < 999)):
            raise RuntimeError(f"Wrong order, lifetime, warmup or request duration at {line}")
        previous = end
    phases = {}
    shaders = None
    for phase, line in zip(("CLOSED", "IDLE", "SWEPT"), lines[-4:-1]):
        match = re.fullmatch(rf"REUSE_{phase} (\d+) 0 (\d+)", line)
        if not match:
            raise RuntimeError(f"Missing cleanup at {phase}")
        elapsed, count = map(int, match.groups())
        if (elapsed < previous or (phase == "IDLE" and elapsed - previous < 59999) or
                (shaders is not None and count > shaders)):
            raise RuntimeError(f"Invalid cleanup at {phase}")
        phases[phase] = dict(atMs=elapsed, shaders=count)
        previous, shaders = elapsed, count
    return dict(mode=mode, unity=lines[1].split()[-1], rounds=rounds, variants=variants,
                elapsedMs=end, cleanup=phases)


def check_clocks(rows, *, two_hours=False):
    # Darwin 的 MONOTONIC_RAW 计入系统休眠，UPTIME_RAW 不计入。两个时钟同时采样。
    if len(rows) < 2:
        raise RuntimeError("Missing clock samples")
    offsets = [continuous - awake for awake, continuous in rows]
    difference = max(offsets) - min(offsets)
    if difference > .1 or any(not 0 < a2 - a <= 30 or b2 <= b for (a, b), (a2, b2) in zip(rows, rows[1:])):
        raise RuntimeError("Sleep or gap in the clock trace")
    if two_hours and rows[-1][0] - rows[0][0] < 7200:
        raise RuntimeError("Clock trace does not cover two hours")
    return difference


def sample_heap(folder, pid, label):
    path = folder / f"{label}.heap"
    with path.open("xb") as stream:
        subprocess.run(["heap", "-s", "--showSizes", "--noContent", str(pid)],
                       stdout=stream, stderr=subprocess.STDOUT, timeout=25, check=True)
    text = path.read_text(errors="replace")
    result = {}
    for name in ("NSMutableArray", "NSTaggedPointerStringCStringContainer"):
        match = re.search(rf"^\s*(\d+)\s+\d+\s+[\d.]+\s+{name}\s+ObjC\b", text, re.M)
        if not match:
            raise RuntimeError(f"Missing {name} in {path}")
        result[name] = int(match[1])
    return result


def worker_pools(text):
    # leaks 的 ** 表示仅由自动释放池持有。不得把不完整的报告当作零残留。
    total = re.search(r"^\s*Total entries in autoreleasepools:\s*(\d+)\s*$", text, re.M)
    if not total or not re.search(r"Number of autoreleases coalesced into previous entries:\s*\d+\s*$", text):
        raise RuntimeError("Incomplete autorelease pool report")
    entries = {"NSMutableArray": set(), "NSTaggedPointerStringCStringContainer": set()}
    rows = 0
    worker = found = False
    for line in text.splitlines():
        if line.startswith("Thread "):
            worker = ": Job.Worker " in line
            found |= worker
        entry = re.match(r"\s*(\*\*\s+)?\d+:", line)
        if not entry:
            continue
        rows += 1
        if worker and entry[1]:
            item = re.search(r"<(\w+) (0x[0-9a-fA-F]+)>", line)
            if item and item[1] in entries:
                entries[item[1]].add(item[2])
    if rows != int(total[1]):
        raise RuntimeError("Autorelease pool entry count mismatch")
    if not found:
        raise RuntimeError("No Job.Worker threads in pool report")
    return {name: len(values) for name, values in entries.items()}


def pool_snapshot(folder, pid, phase):
    report = folder / (phase + ".pools")
    with report.open("xb") as stream:
        result = subprocess.run(["leaks", "--autoreleasePools", "--noContent", "--nostacks", str(pid)],
                                stdout=stream, stderr=subprocess.STDOUT, timeout=20)
    if result.returncode not in (0, 1):
        raise RuntimeError(f"Could not inspect worker pools: {report}")
    counts = worker_pools(report.read_text(errors="replace"))
    return dict(phase=phase, counts=counts, sha256=digest(report), exit=result.returncode)


def observe(folder, executable, content, mode, rounds, variants, probe):
    folder.mkdir()
    log = folder / "player.log"
    cmd = [executable, "-force-metal", "-batchmode", "-logFile", log,
           "-assetsStress", str(rounds), "0", content, "-assetsCompare", mode]
    clocks, snapshots, pools = [], [], []
    marks = [30, 1800, 3600, 5400, 7080] if rounds >= SOAK_ROUNDS else []
    origin = time.monotonic()
    closed_at = None
    env = dict(os.environ, MallocStackLogging="1") if probe else None
    with (folder / "stdout").open("xb") as stdout, (folder / "clocks.tsv").open("x") as data:
        with subprocess.Popen(cmd, stdout=stdout, stderr=subprocess.STDOUT, env=env) as proc:
            try:
                while proc.poll() is None:
                    awake = time.clock_gettime(time.CLOCK_UPTIME_RAW)
                    continuous = time.clock_gettime(time.CLOCK_MONOTONIC_RAW)
                    elapsed = time.monotonic() - origin
                    if elapsed > rounds * 2 + 200:
                        raise RuntimeError("Metal comparison timed out")
                    rss = subprocess.run(["ps", "-p", str(proc.pid), "-o", "rss="],
                                         capture_output=True, text=True, timeout=5).stdout.strip()
                    if not rss and proc.poll() is not None:
                        break
                    print(awake, continuous, int(rss), file=data, flush=True)
                    clocks.append((awake, continuous))
                    if marks and elapsed >= marks[0]:
                        counts = sample_heap(folder, proc.pid, marks.pop(0))
                        snapshots.append(dict(processSec=round(elapsed, 2), rssKiB=int(rss), **counts))
                    if probe and log.exists():
                        trace = log.read_text(errors="replace")
                        if closed_at is None and "REUSE_CLOSED " in trace:
                            closed_at = elapsed
                            pools.append(pool_snapshot(folder, proc.pid, "closed"))
                        elif len(pools) == 1 and elapsed - closed_at >= 40:
                            pools.append(pool_snapshot(folder, proc.pid, "idle"))
                            if "REUSE_IDLE " in log.read_text(errors="replace"):
                                raise RuntimeError("Idle sample overlapped the diagnostic sweep")
                        elif len(pools) == 2 and "REUSE_SWEPT " in trace:
                            pools.append(pool_snapshot(folder, proc.pid, "swept"))
                    time.sleep(2)
                if proc.returncode:
                    raise RuntimeError(f"Player exited {proc.returncode}. Inspect {log}")
            finally:
                if proc.poll() is None:
                    proc.kill()
    check_native_leaks(log)
    result = check_samples(check_player_log(log), mode, rounds, variants)
    if probe and len(pools) != 3:
        raise RuntimeError("Missing worker pool snapshots")
    if marks or (rounds >= SOAK_ROUNDS and result["elapsedMs"] < 7200000):
        raise RuntimeError("Incomplete two-hour comparison")
    result.update(clockDriftSec=check_clocks(clocks, two_hours=rounds >= SOAK_ROUNDS), logSha256=digest(log),
                  clockSha256=digest(folder / "clocks.tsv"), snapshots=snapshots, workerPools=pools)
    return result


def compare(output, app, content, variants, rounds, probe=False):
    if sys.platform != "darwin" or rounds < 2 or variants < 1:
        raise ValueError("Use macOS with at least two requests and a positive variant count")
    binary = app / "Contents/MacOS/AssetsDemo"
    metadata = app / "Contents/Resources/Data/il2cpp_data/Metadata/global-metadata.dat"
    check_metadata(metadata.read_bytes(), True)
    catalog = content / "catalog.json"
    manifest = json.loads(catalog.read_bytes())
    if manifest["Platform"] != "StandaloneOSX" or (probe and rounds != 30):
        raise ValueError("Expected a macOS catalog and a separate 30-request pool probe")
    output.mkdir(parents=True)

    def fingerprints():
        for bundle in manifest["Bundles"]:
            if digest(content / bundle["Name"]) != bundle["Sha256"]:
                raise RuntimeError(f"Bundle differs from catalog: {bundle['Name']}")
        frameworks = app / "Contents/Frameworks"
        return dict(catalog=digest(catalog), executable=digest(binary), metadata=digest(metadata),
                    assembly=digest(frameworks / "GameAssembly.dylib"), engine=digest(frameworks / "UnityPlayer.dylib"))

    identity = fingerprints()
    with ThreadPoolExecutor(max_workers=2) as pool:
        jobs = [pool.submit(observe, output / mode, binary, content, mode, rounds, variants, probe) for mode in MODES]
        runs = [job.result() for job in jobs]
    if any(run["unity"] != manifest["UnityVersion"] for run in runs) or fingerprints() != identity:
        raise RuntimeError("Player or catalog changed during the comparison")
    result = dict(**identity, twoHours=rounds >= SOAK_ROUNDS, runs=runs)
    (output / "summary.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("app", type=Path)
    parser.add_argument("content", type=Path)
    parser.add_argument("--variants", type=int, required=True)
    workload = parser.add_mutually_exclusive_group()
    workload.add_argument("--rounds", type=int, default=SOAK_ROUNDS)
    workload.add_argument("--probe-pools", action="store_true", help="Trace worker pools in a separate 30-request run")
    args = parser.parse_args()
    compare(args.output.resolve(), args.app.resolve(strict=True), args.content.resolve(strict=True),
            args.variants, 30 if args.probe_pools else args.rounds, args.probe_pools)
