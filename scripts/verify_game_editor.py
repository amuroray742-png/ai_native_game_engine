"""Create an external disposable game and run its scene and dependency PlayMode checks."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET

from new_game import ROOT, create


def verify(output):
    if output == ROOT or ROOT in output.parents:
        raise ValueError("Choose a verification directory outside the framework checkout.")
    output.mkdir(parents=True, exist_ok=False)
    game = create(output / "Game", features=("physics", "multiplayer"))
    tests = game / "Unity/Assets/Tests"
    shutil.copyfile(ROOT / "tests/scaffold/DependencyPlayTests.cs", tests / "DependencyPlayTests.cs")
    path = tests / "ScorePlayTests.asmdef"
    assembly = json.loads(path.read_bytes())
    assembly["references"].append("AiNative.UnityCore.Network")
    assembly["precompiledReferences"].extend(["AiNative.Physics.dll", "AiNative.Physics.Jolt.dll",
                                              "AiNative.Multiplayer.Protocol.dll", "Google.Protobuf.dll"])
    path.write_bytes((json.dumps(assembly, indent=2) + "\n").encode())
    report = output / "play.xml"
    subprocess.run(["unity", "test", str(game / "Unity"), "--mode", "PlayMode", "--output", str(report),
                    "--timeout", "600"], check=True)
    results = {case.get("name"): case.get("result") for case in ET.parse(report).iter("test-case")}
    for test in ("ClickShowsTheScoreFromTheGameRules", "JoltCreatesAndStepsAWorld", "NetworkPackageAndPublicProtocolAreAvailable"):
        if results.get(test) != "Passed":
            raise RuntimeError(f"Missing passing result for {test}: {report}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="new directory outside the framework checkout")
    verify(parser.parse_args().output.resolve())
