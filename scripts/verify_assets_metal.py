"""Isolated macOS ARM64 IL2CPP verification for AssetsDemo and its Metal shader lifetime."""
import argparse
from collections import Counter, defaultdict
import hashlib
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import check_log
from verify_shader_collection import collection_outputs
from verify_unity_assets import check_native_leaks, is_expected_injection

ROOT = Path(__file__).resolve().parents[1]
CASES = ("load", "immediate", "cancel", "shared64", "held", "restart")
SWITCHES = ("-assetsSmoke", "-assetsShaderProbe", "-assetsFailAt", "-assetsResult",
            "-assetsDestroyAfterFirstLoad", "-variantExpect", "-variantResult", "-assetsStress", "-assetsQuitPending", "-assetsCompare")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_metadata(data, acceptance):
    if b"AssetsDemoBootstrap" not in data:
        raise RuntimeError("Missing AssetsDemo IL2CPP metadata")
    for name in (*SWITCHES, "ShaderProbeVerification", "AssetsMetalStress"):
        if (name.encode() in data) != acceptance:
            raise RuntimeError(f"Unexpected {name} in IL2CPP metadata, acceptance={acceptance}")


def audit(app, content, acceptance):
    data = app / "Contents/Resources/Data"
    binary = app / "Contents/MacOS/AssetsDemo"
    if subprocess.check_output(["lipo", "-archs", binary], text=True).strip() != "arm64":
        raise RuntimeError(f"Expected arm64 Player: {app}")
    managed = app.parent / "AssetsDemo_BackUpThisFolder_ButDontShipItWithYourGame/Managed"
    names = {item.name for item in managed.glob("*.dll")}
    if "AssetsDemo.dll" not in names or any(name.endswith(("Tests.dll", ".Editor.dll", ".TestSupport.dll"))
                                           for name in names):
        raise RuntimeError(f"Unexpected Player assembly inventory: {names}")
    metadata = data / "il2cpp_data/Metadata/global-metadata.dat"
    check_metadata(metadata.read_bytes(), acceptance)
    deployed = data / "StreamingAssets/AiNativeAssets"
    catalog = json.loads((content / "catalog.json").read_bytes())
    files = {"catalog.json", *(bundle["Name"] for bundle in catalog["Bundles"])}
    if catalog["Platform"] != "StandaloneOSX" or {item.name for item in deployed.iterdir()} != files:
        raise RuntimeError(f"Unexpected runtime files or platform: {deployed}")
    for name in files:
        if digest(content / name) != digest(deployed / name):
            raise RuntimeError(f"Changed after deployment: {name}")
    return dict(binary=digest(binary), metadata=digest(metadata), catalog=digest(deployed / "catalog.json"),
                gameAssembly=digest(app / "Contents/Frameworks/GameAssembly.dylib"), bundles=len(files)-1)


def timing(counts):
    total = sum(counts.values())
    if not total:
        raise RuntimeError("Missing timing samples")
    result = {"count": total, "max": max(counts)}
    seen = 0
    for value, n in sorted(counts.items()):
        seen += n
        for pct in (50, 95, 99):
            if seen * 100 >= pct * total:
                result.setdefault(f"p{pct}", value)
    return result


def stress_cases(rounds, burst):
    if rounds < 1 or burst < 0:
        raise ValueError("Rounds must be positive and burst cannot be negative")
    if burst == 0:
        return [("normal", rounds, 0)]
    return [("normal", min(rounds, 36), 0), ("mixed", rounds, burst)]


def check_variants(text, log):
    # A strict Player can report a missing pass even when warmedUpVariantCount is complete.
    missing = re.search(r"^Shader .+: variant .+ not found\b.*", text, re.MULTILINE)
    if missing:
        raise RuntimeError(f"Missing Player variant in {log}: {missing[0]}")


def stress_report(log, rounds, burst):
    # The sequence distinguishes clean restarts from simulated forced shutdown and the final burst.
    expected = [(0, "start")]
    for i in range(1, rounds + 1):
        expected.extend((i, kind) for kind in CASES)
        if burst:
            expected.append((i, "force"))
    expected.extend([(rounds + 1, "force")] * burst)
    expected.extend([(rounds + 1, "beforeSweep"), (rounds + 1, "sweep")])
    rows = []
    frames = Counter()
    started = False
    variants = None
    forced_shaders = None
    with log.open(encoding="utf-8", errors="replace") as source:
        for line in source:
            if not line.startswith("METAL_"):
                if line.startswith("Shader "):
                    check_variants(line, log)
                continue
            if line.startswith("METAL_BEGIN "):
                if started or line.strip() != f"METAL_BEGIN parallel=True rounds={rounds} burst={burst}":
                    raise RuntimeError("Expected one parallel Metal Player run")
                started = True
                continue
            if not started or variants is not None:
                raise RuntimeError("Trace outside run")
            if line.startswith("METAL_INLINE_PENDING "):
                continue
            reclaim = re.fullmatch(r"METAL_RECLAIM shaders=(\d+) remaining=(\d+)", line.strip())
            if reclaim:
                if not burst or forced_shaders is not None or not rows or rows[-1]["kind"] != "sweep":
                    raise RuntimeError("Unexpected shader reclamation result")
                forced_shaders = int(reclaim[1])
                if int(reclaim[2]):
                    raise RuntimeError("Residual shaders after sweep")
                continue
            end = re.fullmatch(rf"METAL_END rounds={rounds} burst={burst} variants=([1-9][0-9]*)", line.strip())
            if end:
                variants = int(end[1])
                continue
            if not line.startswith("METAL_SAMPLE "):
                raise RuntimeError(f"Unexpected trace: {line[:80]}")
            _, number, kind, elapsed, ready, action, close, live, allocated, graphics, raw = line.split(maxsplit=10)
            values = [float(elapsed), float(ready), float(action), float(close)]
            intervals = json.loads(raw)
            if (not all(math.isfinite(x) and x >= 0 for x in (*values, *intervals))
                    or min(int(live), int(allocated), int(graphics)) < 0
                    or (rows and values[0] < rows[-1]["time"])):
                raise RuntimeError(f"Invalid sample: {kind}")
            if kind not in ("beforeSweep", "sweep"):
                frames.update(intervals)
            rows.append(dict(round=int(number), kind=kind, time=values[0], ready=values[1], action=values[2],
                             close=values[3], live=int(live), allocated=int(allocated), graphics=int(graphics)))
    if not variants or [(r["round"], r["kind"]) for r in rows] != expected:
        raise RuntimeError("Incomplete or reordered stress trace")
    if rows[-1]["live"] > rows[0]["live"]:
        raise RuntimeError("Residual shader collections after sweep")
    costs = defaultdict(lambda: defaultdict(Counter))
    for row in rows:
        kind = row["kind"]
        # Only elapsed time after warmup counts. Allow 10 ms between WarmUp returning and the
        # consumer timestamp (observed up to 8 ms of scheduling jitter during concurrent builds).
        if kind in ("immediate", "shared64", "cancel", "restart", "held"):
            if row["action"] + row["close"] < 990:
                raise RuntimeError(f"Early release: {kind}, round {row['round']}")
        if kind == "force" and row["live"] == 0:
            raise RuntimeError("Premature destruction during force")
        if not burst and row["live"] > rows[0]["live"]:
            raise RuntimeError(f"Unexpected collection after {kind}")
        if kind in (*CASES, "force"):
            for field in ("ready", "action", "close"):
                costs[kind][field][row[field]] += 1
    if burst and not forced_shaders:
        raise RuntimeError("Missing shader reclamation samples")
    # Track comparable points in each generation, excluding startup and the final diagnostic sweep.
    restarts = [row for row in rows if row["kind"] == "restart"]
    last = next(row for row in reversed(rows) if row["round"] == rounds)
    return dict(variants=variants, rounds=rounds, burst=burst, frameMs=timing(frames),
                loopMs=round(last["time"] - rows[0]["time"], 3), forcedShaders=forced_shaders,
                restarts=[row for row in restarts if row["round"] in (1, rounds) or row["round"] % 120 == 0],
                costsMs={k: {key: timing(c) for key, c in values.items()} for k, values in costs.items()},
                peakAllocated=max(row["allocated"] for row in rows),
                peakGraphics=max(row["graphics"] for row in rows) or None,
                checkpoints=[rows[0], rows[1], rows[-3-burst], rows[-2], rows[-1]], logSha256=digest(log))


def run(output, label, command, timeout, *, expected=0, sample=False):
    command = list(map(str, command))
    log = output / (label + ".log")
    print(label, flush=True)
    start = time.monotonic()
    peak = 0
    with (output / (label + ".stdout")).open("xb") as stdout:
        with subprocess.Popen(command, cwd=ROOT, stdout=stdout, stderr=subprocess.STDOUT) as proc:
            try:
                if sample:
                    with (output / (label + ".rss")).open("x") as series:
                        while proc.poll() is None:
                            elapsed = time.monotonic() - start
                            if elapsed > timeout:
                                raise subprocess.TimeoutExpired(command, timeout)
                            rss = subprocess.run(["ps", "-p", str(proc.pid), "-o", "rss="],
                                                 capture_output=True, text=True).stdout.strip()
                            if rss:
                                peak = max(peak, int(rss))
                                print(round(elapsed, 3), rss, file=series, flush=True)
                            time.sleep(.5)
                proc.wait(timeout=timeout)
            finally:
                if proc.poll() is None:
                    proc.kill()
                result = dict(command=command, seconds=round(time.monotonic() - start, 3), exit=proc.wait())
                (output / (label + ".json")).write_text(json.dumps(result, indent=2), encoding="utf-8")
    if result["exit"] != expected:
        raise RuntimeError(f"{label} exited {result['exit']}, expected {expected}. Inspect {output}")
    check_native_leaks(log)
    if sample and not peak:
        raise RuntimeError(f"No RSS samples for {label}")
    return peak


def check_player_log(log, injection=None):
    allowed = [f"InvalidOperationException: Injected AssetsDemo failure at {injection}"] if injection else []
    check_log(log, allowed)
    text = log.read_text(encoding="utf-8", errors="replace")
    if "Initializing Metal device caps:" not in text:
        raise RuntimeError(f"Metal did not start: {log}")
    check_variants(text, log)
    if re.search(r"(?m)^(?:Shader error|Crash!!!)", text) or (allowed and allowed[0] not in text.splitlines()):
        raise RuntimeError(f"Unexpected Player log: {log}")
    return text


def player_cases(output, app, content, rounds, burst, *, batch):
    def launch(label, args, *, expected=0, sample=False, window=False):
        log = output / (label + ".log")
        command = [app / "Contents/MacOS/AssetsDemo", "-force-metal", "-screen-fullscreen", "0",
                   "-screen-width", "900", "-screen-height", "650", "-logFile", log]
        if not window:
            command.append("-batchmode")
        peak = run(output, label, [*command, *args], 120 + rounds * 12 + burst if sample else 120,
                   expected=expected, sample=sample)
        return check_player_log(log, label if expected else None), peak

    for stage in ("after-start", "after-first-load"):
        result = output / (stage + ".result.json")
        launch(stage, ["-assetsSmoke", "-assetsFailAt", stage, "-assetsResult", result], expected=1)
        if not is_expected_injection(json.loads(result.read_bytes()), stage):
            raise RuntimeError(f"Unexpected injected failure: {stage}")

    destroyed = output / "destroy.result.json"
    launch("destroy", ["-assetsSmoke", "-assetsDestroyAfterFirstLoad", "-assetsResult", destroyed])
    if json.loads(destroyed.read_bytes()) != dict(success=True, message="PASS: scene destruction cancelled work and released resources"):
        raise RuntimeError("Scene destruction did not cancel work and release resources")

    for number in range(3):
        text, _ = launch(f"quit-{number}", ["-assetsStress", 1, 0, content, "-assetsQuitPending"])
        if not re.search(r"METAL_QUIT_PENDING variants=[1-9]\d*\n.*METAL_QUIT_CLEAN", text, re.S):
            raise RuntimeError("Missing cleanup during pending close")

    # A successful fresh Player must still load and render after pending-close exits.
    result = output / "smoke.result.json"
    text, _ = launch("smoke", ["-assetsSmoke", "-assetsShaderProbe", "-assetsResult", result])
    if (json.loads(result.read_bytes()) != dict(success=True, message="PASS: shared resources, pool, scene, script types, restart and cleanup")
            or "PASS: URP Lit, Unlit, Shader Graph, runtime keywords and collection warmup" not in text
            or not all(result.with_suffix(suffix).stat().st_size > 0 for suffix in (".png", ".shader.png"))):
        raise RuntimeError("Missing Player or URP evidence")

    results = {}
    for label, n, forced in stress_cases(rounds, burst):
        _, peak = launch(label, ["-assetsStress", n, forced, content], sample=True, window=not batch)
        report = stress_report(output / (label + ".log"), n, forced)
        report["peakRssKiB"] = peak
        results[label] = report
    return results


def check_recording(build_log, reports):
    counts = re.findall(r"^METAL_RECORDING variants=([1-9]\d*)$", build_log, re.MULTILINE)
    if len(counts) != 1 or not reports or any(report["variants"] != int(counts[0]) for report in reports.values()):
        raise RuntimeError("Player variant count differs from the source recording")


def merged_inputs(root):
    inputs = {}
    for mode in ("On", "Off"):
        directory = root / ("artifacts-" + mode)
        generated = json.loads((directory / "Merged.shadervariants.generation.json").read_bytes())["Variants"]
        paths = set()
        for backend, (folder, warmup, catalog) in collection_outputs(directory).items():
            collections = [entry["Path"] for entry in catalog["Assets"] if entry["Path"].endswith(".shadervariants")]
            if (warmup.get("domainReload") != mode or warmup["platform"] != "StandaloneOSX" or type(generated) is not int or
                    generated != warmup["variants"] or len(collections) != 1 or
                    not collections[0].endswith("/Merged.shadervariants")):
                raise RuntimeError(f"Expected the generated macOS collection and matching warmup: {folder}")
            paths.add(collections[0])
            inputs[f"{backend}-{mode}"] = (folder, generated)
        if len(paths) != 1:
            raise RuntimeError(f"Mismatched collection runs for domain reload {mode}")
    return inputs


def check_merged(output, app, inputs):
    results = {}
    for key, (folder, variants) in sorted(inputs.items()):
        label = "merged-" + key
        log = output / (label + ".log")
        run(output, label, [app / "Contents/MacOS/AssetsDemo", "-force-metal", "-batchmode",
                            "-logFile", log, "-assetsStress", 1, 0, folder], 180)
        check_player_log(log)
        report = stress_report(log, 1, 0)
        if report["variants"] != variants:
            raise RuntimeError(f"Player variant count differs from merged collection: {key}")
        results[key] = {"catalog": digest(folder / "catalog.json"), "variants": variants}
    return results


def verify(output, rounds, burst, recorded, batch, recording=None, merged=None):
    if sys.platform != "darwin":
        raise ValueError("Use macOS")
    stress_cases(rounds, burst)
    inputs = merged_inputs(merged) if merged else None
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / "examples/unity/AssetsDemo", workspace)
    content = project / "Assets/StreamingAssets/AiNativeAssets"
    if content.exists():
        shutil.move(content, output / "copied-development-content")
    for name in ("Editor/AssetsMetalBuild.cs", "AssetsMetalStress.cs"):
        shutil.copyfile(ROOT / "scripts/unity" / Path(name).name, project / "Assets" / name)

    def editor(label, method, *args):
        run(output, label, ["unity", "run", project, "--timeout", "1600", "--log-file",
                            output / (label + ".log"), "--no-tail", "--format", "json",
                            "--", "-executeMethod", method, *args], 1700)

    editor("forward", "ExampleUrpSetup.Forward")
    editor("fixture", "ShaderProbeSetup.Create")
    editor("sbp", "AssetsDemoSetup.BuildContentSbp")
    summary = {"batch": batch}
    for kind in ("Ordinary", "Acceptance"):
        app = workspace / kind / "AssetsDemo.app"
        editor(kind, "AssetsMetalBuild." + kind, "-playerOutput", app)
        summary[kind] = audit(app, content, kind == "Acceptance")
    if recording:
        # An explicit comparison with the raw recording. Never replace an existing failing catalog.
        shutil.copyfile(ROOT / "scripts/unity/AssetsMetalRecording.cs", project / "Assets/Editor/AssetsMetalRecording.cs")
        asset = project / "Assets/MetalRecording.shadervariants"
        shutil.copyfile(recording, asset)
        summary["recordingSha256"] = digest(asset)
        editor("recording", "AssetsMetalRecording.Build")
        recorded = output / "recording-content"
        shutil.move(project / "TestResults/MetalRecording", recorded)
    if inputs:
        summary["merged"] = check_merged(output, workspace / "Acceptance/AssetsDemo.app", inputs)
        recorded, expected = inputs["ScriptableBuildPipeline-On"]
    source = recorded or content
    summary["stressCatalog"] = digest(source / "catalog.json")
    summary["stress"] = player_cases(output, workspace / "Acceptance/AssetsDemo.app",
                                     recorded or "deployed", rounds, burst, batch=batch)
    if recording:
        check_recording((output / "recording.log").read_text(encoding="utf-8"), summary["stress"])
    if inputs and any(report["variants"] != expected for report in summary["stress"].values()):
        raise RuntimeError("Stress run did not warm up the merged collection in full")
    (output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    inputs = parser.add_mutually_exclusive_group()
    inputs.add_argument("--recorded", type=Path, help="Existing macOS collection directory with catalog.json")
    inputs.add_argument("--recording", type=Path, help="Build a separate SBP control from AssetsDemo Recorded.shadervariants")
    inputs.add_argument("--merged", type=Path, help="Check both backends and reload modes from verify_shader_collection, then stress SBP On")
    parser.add_argument("--rounds", type=int, default=120)
    parser.add_argument("--burst", type=int, default=64,
                        help="Extra forced shutdowns after mixed rounds. Use 0 for uncapped normal rounds only.")
    parser.add_argument("--batch", action="store_true", help="Use -batchmode instead of windowed stress runs")
    args = parser.parse_args()
    verify(args.output.resolve(), args.rounds, args.burst,
           args.recorded.resolve(strict=True) if args.recorded else None, args.batch,
           args.recording.resolve(strict=True) if args.recording else None,
           args.merged.resolve(strict=True) if args.merged else None)
