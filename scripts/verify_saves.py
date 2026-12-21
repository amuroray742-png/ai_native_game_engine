"""Create an auditable save regression report. Release exits 2 when platform evidence is incomplete."""
import argparse
from itertools import combinations, product
import json
from pathlib import Path
import platform
import subprocess
import sys
import xml.etree.ElementTree as ET

from verify_save_history import verify as verify_history
from save_release import TARGETS, assess, revision, source_inputs, input_digest


ROOT = Path(__file__).resolve().parents[1]
RUNNER = ROOT / "examples/AiNative.Examples.Runner/bin/Debug/net10.0/AiNative.Examples.Runner.dll"


def dump(path, value):
    path.write_text(json.dumps(value, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def audit_samples(samples, original, seed):
    required = {"v1-a", "v1-b", "played", "future", "broken", "negative", "max"}
    ids = [s["id"] for s in samples]
    start = len(original)
    if (samples[:start] != original or len(set(ids)) != len(ids) or not required <= set(ids[:start])
            or len(samples) != start + 14 + 32):
        raise ValueError("Missing or duplicate save cases")

    def pairs(rows):
        return {pair for row in rows for pair in combinations(enumerate(row), 2)}

    limit = 2**31 - 1
    possible = {row for row in product((1, 2), (0, 7, 12, limit), (0, 12, limit)) if row[1] <= row[2]}
    observed = set()
    for i, sample in enumerate(samples[start:start + 14], start + 1):
        row = (sample["version"], sample["score"], sample["best"])
        if (sample["id"] != f"pair-{i}" or sample["seed"] != seed or sample["source"] != "Constructed"
                or sample["expected"] != row[1] or row not in possible or row in observed):
            raise ValueError(f"Invalid pair case {i}")
        observed.add(row)
    if pairs(observed) != pairs(possible):
        raise ValueError("Missing feasible value pairs")

    state = seed or 1
    for i, sample in enumerate(samples[start + 14:], start + 15):
        state ^= (state << 13) & 0xffffffff
        state ^= state >> 17
        state ^= (state << 5) & 0xffffffff
        score = state % 100000
        invalid = score % 2 == 1
        if (sample["id"] != f"mutation-{i}" or sample["seed"] != seed or sample["version"] != 1 or
                sample["source"] != ("Invalid" if invalid else "Constructed") or sample["score"] != score or
                sample["best"] != (score - 1 if invalid else score + 1) or sample["expected"] != (None if invalid else score)):
            raise ValueError(f"Mutation {i} disagrees with seed {seed}")
    return {"fixed": start, "pairwise": len(observed), "valuePairs": len(pairs(observed)), "mutations": 32}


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
        if args.level == "Release":
            report["inputs"] = input_digest(source_inputs(ROOT))
        check("architecture", [sys.executable, "scripts/check_architecture.py"])
        check("references", [sys.executable, "-m", "unittest", "discover", "-s", "scripts", "-p", "test_check_architecture.py"])
        if not args.no_build:
            build = ["dotnet", "build", "--no-restore"]
            if args.level == "Release":
                build.append("--no-incremental")
            if not check("restore", ["dotnet", "restore", "--locked-mode"]) or not check("build", build):
                return 1
        command = ["dotnet", "test", "tests/AiNative.Save.Tests", "--no-build", "--no-restore",
                   "--logger", "trx", "--results-directory", str(output / "unit")]
        if args.level == "Quick":
            command += ["--filter", "FullyQualifiedName!~StorageTests"]
            report["skipped"].append("File store and process termination tests require Full")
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
            report["tests"]["samples"].update(audit_samples(samples, original, args.seed))
        if args.level in ("Full", "Release"):
            report["tests"]["history"] = verify_history(output / "history", RUNNER)
        if args.level == "Release":
            assess(report, args.player_project, args.target, args.durability, args.device_evidence)
            if revision(ROOT) != report["commit"] or report["inputs"] != input_digest(source_inputs(ROOT)):
                report["failures"].append("Framework revision changed during verification")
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
    except (OSError, ValueError, KeyError, TypeError, AttributeError, OverflowError, ET.ParseError, subprocess.SubprocessError) as error:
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
    parser.add_argument("--target", action="append", choices=TARGETS)
    parser.add_argument("--durability", default="normal", choices=("normal", "strong"))
    parser.add_argument("--device-evidence", type=Path)
    args = parser.parse_args()
    if args.level == "Release" and args.no_build:
        parser.error("Release must rebuild the current commit. Remove --no-build or use Full for local checks.")
    if args.level != "Release" and (args.target or args.device_evidence or args.player_project or args.durability != "normal"):
        parser.error("Platform and durability evidence is only evaluated for Release")
    if args.level != "Quick" and (args.replay or args.cases.resolve() != ROOT / "examples/data/save-cases.jsonl"):
        parser.error("Only Quick allows targeted replay or custom cases")
    sys.exit(run(args))
