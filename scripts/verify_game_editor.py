"""Create an external disposable game and run its scene and dependency PlayMode checks."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

from new_game import ROOT, create


def install_physics_guide(game):
    """按随附文档的分层示例写入代码，让 .NET 和 Unity 实际编译它。"""
    rules, hosting = re.findall(r"```csharp\n(.*?)```", (game / "docs/physics.md").read_text(encoding="utf-8"), re.DOTALL)
    source = game / "Unity/Assets/Game"
    (source / "Rules/PhysicsRound.cs").write_text(rules, encoding="utf-8")
    (source / "Hosting/PhysicsRounds.cs").write_text(hosting, encoding="utf-8")


def verify(output):
    if output == ROOT or ROOT in output.parents:
        raise ValueError("Choose a verification directory outside the framework checkout.")
    output.mkdir(parents=True, exist_ok=False)
    game = create(output / "Game", features=("physics", "multiplayer"))
    install_physics_guide(game)
    tests = game / "Unity/Assets/Tests"
    for name in ("DependencyPlayTests.cs", "ApplicationPlayTests.cs"):
        shutil.copyfile(ROOT / "tests/scaffold" / name, tests / name)
    path = tests / "ScorePlayTests.asmdef"
    assembly = json.loads(path.read_bytes())
    assembly["references"].extend(["AiNative.UnityCore", "AiNative.UnityCore.Network"])
    assembly["precompiledReferences"].extend(["AiNative.Physics.dll", "AiNative.Physics.Jolt.dll",
                                              "AiNative.Multiplayer.Protocol.dll", "Google.Protobuf.dll"])
    path.write_bytes((json.dumps(assembly, indent=2) + "\n").encode())
    play(game, output / "play.xml")
    subprocess.run([sys.executable, "Framework/scripts/game.py", "add", "save"], cwd=game, check=True)
    if not (game / "Unity/Assets/Game/GameApplication.Save.cs").is_file():
        raise RuntimeError("Missing save assembly entry after installation")
    shutil.copyfile(ROOT / "tests/scaffold/SaveFaultPlayTests.cs", tests / "SaveFaultPlayTests.cs")
    settings = game / "Unity/ProjectSettings/EditorSettings.asset"
    original = settings.read_text(encoding="utf-8")
    for mode, flag in (("on", 0), ("off", 1)):
        text = original
        for key, value in (("m_EnterPlayModeOptionsEnabled", 1), ("m_EnterPlayModeOptions", flag)):
            text, count = re.subn(rf"(?m)^  {key}: \d+$", f"  {key}: {value}", text)
            if count != 1:
                raise RuntimeError(f"Missing setting {key}")
        settings.write_text(text, encoding="utf-8")
        play(game, output / f"save-reload-{mode}.xml", "FaultedGameDoesNotRetryAutoSaveOrHideExitActions")


def play(game, report, *required):
    subprocess.run(["unity", "test", str(game / "Unity"), "--mode", "PlayMode", "--output", str(report),
                    "--timeout", "600", "--", "-logFile", str(report.with_suffix(".log"))], check=True)
    cases = ET.parse(report).findall(".//test-case")
    if any(case.get("result") != "Passed" for case in cases):
        raise RuntimeError(f"Unexpected test result: {report}")
    results = {case.get("name"): case.get("result") for case in cases}
    for test in ("ClickShowsTheScoreFromTheGameRules", "JoltCreatesAndStepsAWorld", "NetworkPackageAndPublicProtocolAreAvailable",
                 "ReopeningMainKeepsOneApplicationAndOneMenu", *required):
        if results.get(test) != "Passed":
            raise RuntimeError(f"Missing passing result for {test}: {report}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="new directory outside the framework checkout")
    verify(parser.parse_args().output.resolve())
