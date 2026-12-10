"""Compare independent CI evidence, without requiring cross-platform reproducibility."""
import json
from pathlib import Path
import subprocess
import sys

linux, windows, output = [Path(value).resolve() for value in sys.argv[1:]]
output.mkdir(parents=True, exist_ok=False)
host = linux / "examples/AiNative.Examples.Runner/bin/Debug/net10.0/AiNative.Examples.Runner.dll"
results = []
for game, name in (("grid-game", "fixed"), ("physics-sandbox", "physics"),
                   ("physics-workers-0", "workers-0"), ("physics-workers-2", "workers-2"), ("physics-workers-4", "workers-4")):
    paths = [directory / f"TestResults/v2/{name}.replay.json" for directory in (windows, linux)]
    if name != "fixed":
        config_hashes = []
        commands = []
        for os_name, path in zip(("windows", "linux"), paths):
            replay = json.loads(path.read_bytes())
            snapshot = replay["initialSnapshot"]
            if (snapshot["gameId"] != "physics-sandbox" or snapshot["gameVersion"] != 3
                    or snapshot["configuration"]["seats"] != [0, 1, 2, 3] or snapshot["environment"]["os"] != os_name):
                raise RuntimeError(f"{name}: missing four-player arena evidence for {os_name}")
            config_hashes.append(snapshot["configHash"])
            commands.append(replay["commands"])
        if config_hashes[0] != config_hashes[1] or commands[0] != commands[1]:
            raise RuntimeError(f"{name}: different arena inputs across platforms")
    command = ["dotnet", str(host), "compare", "--expected", str(paths[0]), "--actual", str(paths[1])]
    result = subprocess.run(command, capture_output=True, timeout=60)
    (output / (game + ".stdout.json")).write_bytes(result.stdout)
    (output / (game + ".stderr.txt")).write_bytes(result.stderr)
    payload = json.loads(result.stdout)
    if result.returncode not in (0, 3) and not (result.returncode == 2 and payload["code"] == "ComparisonInputMismatch"):
        raise RuntimeError("Comparison tool failed")
    results.append({"game": game, "exitCode": result.returncode, "code": payload["code"]})
(output / "summary.json").write_text(json.dumps({"compatibilityClaim": "same build and environment only", "results": results}, indent=2) + "\n", encoding="utf-8")
