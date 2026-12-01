"""Run the same business workload on the two archived protocol revisions."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess

ROOT = Path(__file__).resolve().parents[2]
VERSIONS = {"json": "8978ebd251e1ad1ec81bf2e4cfe19012ddddd512",
            "protobuf": "af47aede00ff4d03f50964a7d6e9adbfca97ee96"}
TEST = "tests/AiNative.Server.Tests"
FILTER = "FullyQualifiedName~GridLoadTests|FullyQualifiedName~TransportLoadTests"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--pairs", type=int, default=6)
    args = parser.parse_args()
    if args.pairs < 2:
        parser.error("at least two pairs required")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    manifest = {"os": platform.platform(), "cpu": platform.processor(), "processors": os.cpu_count(),
                "sdk": subprocess.check_output(["dotnet", "--version"], cwd=ROOT, text=True).strip(),
                "plannedPairs": args.pairs, "versions": VERSIONS, "fixtureSha256": {}, "commands": [], "runs": []}

    def save():
        (output / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    def run(directory, command, log, env=None):
        manifest["commands"].append({"cwd": str(directory), "argv": list(map(str, command)), "log": log})
        save()
        with (output / log).open("wb") as stream:
            return subprocess.run(command, cwd=directory, env=env, stdout=stream, stderr=subprocess.STDOUT).returncode

    for label, commit in VERSIONS.items():
        checkout = output / label
        patch = ROOT / "scripts/server/performance" / (label + ".patch")
        manifest["fixtureSha256"][label] = hashlib.sha256(patch.read_bytes()).hexdigest()
        steps = [(ROOT, ["git", "clone", "--local", "--no-checkout", str(ROOT), str(checkout)]),
                 (checkout, ["git", "checkout", "--detach", commit]),
                 (checkout, ["git", "apply", "--ignore-space-change", str(patch)]),
                 (checkout, ["dotnet", "restore", TEST, "--locked-mode", "-p:RestorePackagesPath=" + str(ROOT / "third_party/nuget")]),
                 (checkout, ["dotnet", "build", TEST, "-c", "Debug", "--no-restore"])]
        for i, (directory, command) in enumerate(steps):
            log = f"{label}-setup-{i}.log"
            if run(directory, command, log):
                raise SystemExit(f"setup failed: {output / log}")
    failed = False
    for pair in range(1, args.pairs + 1):
        order = list(VERSIONS) if pair % 2 else list(reversed(VERSIONS))
        for label in order:
            name = f"pair-{pair:02}-{label}"
            print(name, flush=True)
            result = output / name
            result.mkdir()
            env = dict(os.environ, AINATIVE_SERVER_EVIDENCE=str(result), AINATIVE_PAIR=str(pair))
            code = run(output / label, ["dotnet", "test", TEST, "--no-build", "--no-restore",
                       "--filter", FILTER, "--results-directory", str(result), "--logger", "trx;LogFileName=checks.trx"],
                       name + ".log", env)
            manifest["runs"].append({"pair": pair, "version": label, "directory": name, "exitCode": code})
            save()
            failed |= code != 0
    raise SystemExit(int(failed))


if __name__ == "__main__":
    main()
