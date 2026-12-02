"""Follow up a completed protocol comparison using its already-built checkouts."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
from compare_protocol_load import ROOT, TEST, VERSIONS


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("--probe", choices=("login", "room"), default="login")
    args = parser.parse_args()
    base = args.baseline.resolve()
    manifest = json.loads((base / "manifest.json").read_text(encoding="utf-8"))
    if manifest["versions"] != VERSIONS or len(manifest["runs"]) != 2 * manifest["plannedPairs"]:
        parser.error("expected all scheduled runs to have finished")
    if any(row["exitCode"] != 0 for row in manifest["runs"]):
        parser.error("expected a paired baseline")
    output = base / (args.probe + "-followup")
    output.mkdir()
    test_name = {"login": "LoginTimingTests", "room": "RoomTimingTests"}[args.probe]
    fixture = ROOT / "scripts/server/performance" / (test_name + ".cs")
    report = {"fixtureSha256": hashlib.sha256(fixture.read_bytes()).hexdigest(), "commands": [], "runs": []}

    def execute(label, command, log, env=None):
        report["commands"].append({"checkout": label, "argv": command, "log": log})
        (output / "manifest.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        with (output / log).open("wb") as stream:
            return subprocess.run(command, cwd=base / label, env=env, stdout=stream, stderr=subprocess.STDOUT).returncode

    for label, commit in VERSIONS.items():
        checkout = base / label
        if subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=checkout, text=True).strip() != commit:
            raise ValueError(f"wrong checkout: {checkout}")
        target = checkout / TEST / "Performance" / fixture.name
        if target.exists():
            raise FileExistsError(target)
        shutil.copyfile(fixture, target)
        if execute(label, ["dotnet", "build", TEST, "--no-restore"], label + "-build.log"):
            raise SystemExit(f"build failed: {label}")
    for pair in range(1, 5):
        for label in (list(VERSIONS) if pair % 2 else list(reversed(VERSIONS))):
            name = f"pair-{pair:02}-{label}"
            dest = output / name
            dest.mkdir()
            print(name, flush=True)
            code = execute(label, ["dotnet", "test", TEST, "--no-build", "--no-restore", "--filter",
                           "FullyQualifiedName~" + test_name, "--results-directory", str(dest),
                           "--logger", "trx;LogFileName=checks.trx"], name + ".log",
                           dict(os.environ, AINATIVE_SERVER_EVIDENCE=str(dest)))
            report["runs"].append({"directory": name, "version": label, "exitCode": code})
            (output / "manifest.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    raise SystemExit(int(any(row["exitCode"] for row in report["runs"])))


if __name__ == "__main__":
    main()
