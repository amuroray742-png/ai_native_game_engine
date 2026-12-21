"""Create an auditable save regression report. Release exits 2 when platform evidence is incomplete."""
import argparse
import json
import math
from pathlib import Path
import platform
import re
import subprocess
import sys
import xml.etree.ElementTree as ET


from check_unity_references import forbidden_player_dll


ROOT = Path(__file__).resolve().parents[1]
RUNNER = ROOT / "examples/AiNative.Examples.Runner/bin/Debug/net10.0/AiNative.Examples.Runner.dll"


def dump(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def revision(folder):
    return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=folder, text=True).strip()


def check_editor(path):
    root = ET.parse(path)
    cases = root.findall(".//test-case")
    expected = {"SaveEditorProbe.LaunchWithReload", "SaveEditorProbe.LaunchWithoutReload"}
    passed = [case.get("fullname") for case in cases if case.get("result") == "Passed"]
    if (not all(passed.count(name) == 1 for name in expected)
            or any(case.get("result") != "Passed" for case in cases)
            or root.getroot().get("result", "Passed") != "Passed"):
        raise ValueError("Missing or failed Editor launch evidence")


def check_inventory(inventory):
    required = {"AiNative.Save.dll", "AiNative.Save.Storage.dll", "AiNative.UnityCore.Save.dll", "Game.PlayerSave.dll"}
    if not required.issubset(inventory) or any(forbidden_player_dll(name) for name in inventory):
        raise ValueError("Player assembly isolation")


def check_phase(path, phase):
    lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
    markers = [line for line in lines if line.startswith("SAVE_")]
    if not markers or markers[0] != "SAVE_CODEC_OK" or markers[-1] != "SAVE_OK " + phase:
        raise ValueError("Missing or conflicting Player evidence for " + phase)
    metrics = markers[1:-1]
    if phase != "timing":
        if metrics:
            raise ValueError("Unexpected Player evidence for " + phase)
        return []
    if len(metrics) != 2 or any(not line.startswith("SAVE_PERF ") for line in metrics):
        raise ValueError("Missing timing samples")
    timing = [json.loads(line.removeprefix("SAVE_PERF ")) for line in metrics]
    validate_timing(timing)
    return timing


def validate_timing(timing):
    if not isinstance(timing, list) or any(not isinstance(item, dict) for item in timing):
        raise ValueError("Expected timing rows")
    if [item.get("mode") for item in timing] != ["full", "incremental"] or any(
            type(item.get("samples")) is not int or item["samples"] != 200 for item in timing):
        raise ValueError("Invalid timings")
    for item in timing:
        for key in ("captureMs", "endToEndMs", "applyMs", "captureAllocationBytes"):
            values = item.get(key)
            if (not isinstance(values, list) or len(values) != 3 or
                    any(type(x) not in (float, int) or not math.isfinite(x) for x in values) or sorted(values) != values):
                raise ValueError("Invalid percentiles for " + key)
            if key != "captureAllocationBytes" and values[0] < 0:
                raise ValueError("Negative timing")
        for key in ("queueDepth", "writeBytes", "sampledManagedPeakBytes"):
            if type(item.get(key)) is not int or item[key] < 0 or (key == "writeBytes" and not item[key]):
                raise ValueError("Invalid counter " + key)


def player_report(project):
    archived = (project / "framework.txt").is_file()
    folder = project if archived else project / "TestResults"
    check_editor(folder / "editor.xml")
    for build in ("ordinary", "acceptance"):
        check_inventory((folder / build / "assemblies.txt").read_text().splitlines())
    for phase in ("upgrade", "restart"):
        check_phase(folder / f"{phase}.log", phase)
    measured = check_phase(folder / "timing.log", "timing")
    timing = json.loads((folder / "timing.json").read_bytes())
    if timing != measured:
        raise ValueError("Timing report does not match the Player log")
    validate_timing(timing)
    for item in timing:
        if item["captureAllocationBytes"][0] <= 0:
            item["captureAllocationBytes"] = None
    sha = (project / "framework.txt").read_text().strip() if archived else revision(project / "Framework")
    if not re.fullmatch("[0-9a-f]{40}", sha):
        raise ValueError("Missing framework revision")
    return {"revision": sha, "modes": ["reload-on", "reload-off"],
            "builds": ["ordinary", "acceptance"], "timing": timing}


def run(args):
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    report = {"level": args.level, "replayOnly": args.replay, "commit": revision(ROOT), "host": platform.platform(), "seed": args.seed,
              "tests": {}, "skipped": [], "unverified": [], "failures": [], "releaseReady": False}

    report["result"] = "failed"

    def check(name, command):
        with (output / (name + ".log")).open("wb") as log:
            result = subprocess.run(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
        report["tests"][name] = {"exit": result.returncode, "command": command}
        if result.returncode:
            report["failures"].append(name)
        return not result.returncode

    try:
        check("architecture", [sys.executable, "scripts/check_architecture.py"])
        check("references", [sys.executable, "-m", "unittest", "discover", "-s", "scripts", "-p", "test_check_architecture.py"])
        if not args.no_build:
            if not check("restore", ["dotnet", "restore", "--locked-mode"]) or not check("build", ["dotnet", "build", "--no-restore"]):
                return 1
        command = ["dotnet", "test", "tests/AiNative.Save.Tests", "--no-build", "--no-restore",
                   "--logger", "trx", "--results-directory", str(output / "unit")]
        if args.level == "Quick":
            command += ["--filter", "FullyQualifiedName!~StorageTests"]
            report["skipped"].append("StorageTests including process termination require Full")
        check("unit", command)
        trx = list((output / "unit").glob("*.trx"))
        tests = [case for path in trx for case in ET.parse(path).findall(".//{*}UnitTestResult")]
        if not tests or any(t.get("outcome") != "Passed" for t in tests):
            report["failures"].append("Missing or incomplete test results")
        report["tests"]["unit"]["passed"] = len([t for t in tests if t.get("outcome") == "Passed"])
        data = args.cases.read_bytes()
        batch = ["dotnet", str(RUNNER), "save-batch"]
        if args.level != "Quick" and not args.replay:
            batch.append(str(args.seed))
        result = subprocess.run(batch, cwd=ROOT, input=data, capture_output=True)
        (output / "cases.jsonl").write_bytes(result.stdout)
        (output / "cases.stderr.txt").write_bytes(result.stderr)
        rows = [json.loads(line) for line in result.stdout.splitlines()]
        failed = [r for r in rows if not r["ok"]]
        counts = {s: sum(row.get("sample", {}).get("source") == s for row in rows)
                  for s in ("Gameplay", "Constructed", "Invalid")}
        report["tests"]["samples"] = {"total": len(rows), "failed": len(failed), "sources": counts}
        if result.returncode or not rows or failed or (not args.replay and not all(counts.values())):
            report["failures"].append("samples")
            lines = [json.dumps(r["sample"]) if "sample" in r else r["input"] for r in failed]
            (output / "failed.jsonl").write_bytes(("\n".join(lines) + "\n").encode() if lines else data)
            report["reproduce"] = ["python", "scripts/verify_saves.py", "Quick", "--replay", "--cases",
                                   str(output / "failed.jsonl"), "--output", str(output / "retry")]
        if args.replay:
            report["skipped"].append("Only the supplied reproducer was replayed")
        elif args.level != "Quick":
            samples = [r.get("sample", {}) for r in rows]
            original = [json.loads(line) for line in data.splitlines()]
            extra = samples[len(original):]
            pairs = sum(s.get("id", "").startswith("pair-") for s in extra)
            mutations = sum(s.get("id", "").startswith("mutation-") for s in extra)
            report["tests"]["samples"].update({"fixed": len(original), "pairwise": pairs, "mutations": mutations})
            if samples[:len(original)] != original or len(original) != 7 or pairs != 14 or mutations != 32:
                report["failures"].append("Incomplete batch")
        if args.level == "Release":
            if args.player_project:
                evidence = player_report(args.player_project.resolve())
                report["windowsPlayer"] = evidence
                if evidence["revision"] != report["commit"]:
                    report["unverified"].append("Windows Player tested at a different revision")
                if any(r["captureAllocationBytes"] is None for r in evidence["timing"]):
                    report["unverified"].append("IL2CPP managed allocation counter unavailable")
            else:
                report["unverified"].append("Windows Editor and Windows x64 IL2CPP need --player-project")
            report["unverified"] += ["Physical full volume and controlled power loss", "Target device suspension and termination",
                                     "Android and iOS devices", "macOS and Linux Players", "Strong durability unsupported"]
        else:
            report["skipped"].append("Release platform evidence")
        if report["failures"]:
            return 1
        if args.level == "Release" and report["unverified"]:
            report["result"] = "incomplete"
            return 2
        report["result"] = "passed"
        report["releaseReady"] = args.level == "Release" and not args.replay
        return 0
    except (OSError, ValueError, KeyError, TypeError, OverflowError, ET.ParseError, subprocess.SubprocessError) as error:
        report["failures"].append(str(error))
        return 1
    finally:
        dump(output / "report.json", report)
        print(report["result"], output / "report.json")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("level", choices=("Quick", "Full", "Release"))
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cases", type=Path, default=ROOT / "examples/data/save-cases.jsonl")
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--replay", action="store_true")
    parser.add_argument("--player-project", type=Path)
    args = parser.parse_args()
    if args.level != "Quick" and (args.replay or args.cases.resolve() != ROOT / "examples/data/save-cases.jsonl"):
        parser.error("Only Quick allows targeted replay or custom cases")
    sys.exit(run(args))
