"""Prepare the standalone GridGame project or compare real PlayMode runs with the CLI."""
import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

from input_config import prepare_input
from unity_plugins import managed_layout, publish_example
from localization import prepare_localization
from unity_packages import copy_verification_project, local_packages, verification_workspace


ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "examples/unity/GridGame"
DATA = ROOT / "examples/data"
GRID_WIRE = ROOT / "examples/AiNative.GridGame.Multiplayer.Protocol"
RUNNER = ROOT / "examples/AiNative.Examples.Runner"

# 其余框架和外观程序集由 Unity 的 Mono 配置提供。
SIMULATION_PLUGINS = (
    "AiNative.Core", "AiNative.Hosting", "AiNative.GridGame", "AiNative.GridGame.Hosting",
    "System.Text.Json", "System.Text.Encodings.Web", "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces",
    "System.Runtime.CompilerServices.Unsafe",
)
PLUGINS = (*SIMULATION_PLUGINS, "AiNative.Save", "AiNative.Save.Storage", "AiNative.Config", "AiNative.Multiplayer.Protocol", "AiNative.GridGame.Multiplayer.Protocol", "Google.Protobuf")


def prepare():
    local_packages(PROJECT)
    target = PROJECT / "Assets/Plugins/AiNative"
    layout = managed_layout(target, (*PLUGINS, "AiNative.Input", "AiNative.Localization", "AiNative.Save.Tools"))
    with publish_example(PROJECT, layout):
        subprocess.run([os.sys.executable, "scripts/game.py", "config", "build"], cwd=ROOT, check=True)
        target.mkdir(parents=True, exist_ok=True)
        subprocess.run(["dotnet", "restore", str(GRID_WIRE), "--locked-mode"], cwd=ROOT, check=True)
        with tempfile.TemporaryDirectory() as publish:
            subprocess.run(["dotnet", "publish", str(GRID_WIRE), "-c", "Release", "--no-restore",
                            "-o", publish], cwd=ROOT, check=True)
            subprocess.run(["dotnet", "publish", "src/AiNative.Config", "-p:RestoreLockedMode=true", "-c", "Release",
                            "-o", publish], cwd=ROOT, check=True)
            subprocess.run(["dotnet", "publish", "src/AiNative.Save.Storage", "-p:RestoreLockedMode=true", "-c", "Release",
                            "-o", publish], cwd=ROOT, check=True)
            subprocess.run(["dotnet", "publish", "src/AiNative.Save.Tools", "-p:RestoreLockedMode=true", "-c", "Release",
                            "-o", publish], cwd=ROOT, check=True)
            editor = target / "Editor"
            editor.mkdir(exist_ok=True)
            shutil.copyfile(Path(publish) / "AiNative.Save.Tools.dll", editor / "AiNative.Save.Tools.dll")
            for name in PLUGINS:
                filename = name + ".dll"
                source, dest = Path(publish) / filename, target / filename
                if not dest.exists() or source.read_bytes() != dest.read_bytes():
                    shutil.copyfile(source, dest)
        prepare_input(PROJECT)
        prepare_localization(PROJECT, strict=True)
    for name in ("grid.scenario.json", "grid.commands.json"):
        source = DATA / name
        bundled = PROJECT / "Assets/StreamingAssets" / name
        bundled.parent.mkdir(parents=True, exist_ok=True)
        if not bundled.exists() or bundled.read_bytes() != source.read_bytes():
            shutil.copyfile(source, bundled)


def run_play_tests(output, gateway_ports=None):
    # 原生 Test Runner 的 ScreenCapture 需要带图形界面的 Game 视图。
    # 普通批处理 CLI 不渲染该视图，使用 Unity CLI 查找固定版本的 Editor。
    inventory = subprocess.check_output(["unity", "editors", "--installed", "--format", "json"])
    version = (PROJECT / "ProjectSettings/ProjectVersion.txt").read_text().splitlines()[0].split()[1]
    editor = next((entry["location"] for entry in json.loads(inventory)["data"]["items"]
                   if entry["version"] == version), None)
    if not editor:
        raise RuntimeError(f"Install Unity Editor {version} to run PlayMode verification.")
    if Path(editor).suffix == ".app":
        editor = str(Path(editor) / "Contents/MacOS/Unity")
    results = {}
    with contextlib.nullcontext(verification_workspace(output)) as work:
        project = copy_verification_project(PROJECT, Path(work))
        build_command = ["unity", "run", str(project), "--timeout", "600", "--format", "json",
                         "--log-file", str(output / "ui-content.log"), "--no-tail", "--", "-executeMethod",
                         "AiNative.Examples.GridGame.Play.Editor.GridUiBuilder.BuildContent"]
        build = subprocess.run(build_command, cwd=ROOT, capture_output=True, timeout=630)
        (output / "ui-content.stdout.json").write_bytes(build.stdout)
        (output / "ui-content.stderr.txt").write_bytes(build.stderr)
        (output / "ui-content.command.json").write_text(json.dumps({"command": build_command, "exitCode": build.returncode}, indent=2))
        if build.returncode != 0:
            raise RuntimeError(f"UI bundle build failed; see {output / 'ui-content.log'}")
        if gateway_ports is None:
            audit = output / "player-scripts.log"
            subprocess.run(["unity", "run", str(project), "--timeout", "600", "--format", "json",
                            "--log-file", str(audit), "--no-tail", "--", "-executeMethod",
                            "AiNative.Examples.GridGame.Play.Editor.GridPlayerAudit.Verify"],
                           cwd=ROOT, timeout=630, check=True)
            verified = [line for line in audit.read_text(errors="replace").splitlines()
                        if line.startswith("Grid profile isolation verified:")]
            if not all(any(line.endswith("acceptance=" + flag) for line in verified) for flag in ("False", "True")):
                raise RuntimeError(f"Missing GridGame Player assembly checks in {audit}")
        settings = project / "ProjectSettings/EditorSettings.asset"
        original = settings.read_text(encoding="utf-8")
        for reload in ("on", "off"):
            report = output / ("reload-" + reload)
            report.mkdir()
            options = "0" if reload == "on" else "1"
            configured = re.sub(r"(?m)^  m_EnterPlayModeOptionsEnabled: \d+$", "  m_EnterPlayModeOptionsEnabled: 1", original)
            configured = re.sub(r"(?m)^  m_EnterPlayModeOptions: \d+$", "  m_EnterPlayModeOptions: " + options, configured)
            settings.write_text(configured, encoding="utf-8")
            xml = report / "playmode.xml"
            env = {**os.environ, "AINATIVE_GRID_INPUTS": str(output), "AINATIVE_GRID_EVIDENCE": str(report),
                   "AINATIVE_DOMAIN_RELOAD": reload}
            remote_case = "TwoClientsFinishAcrossGateways"
            if gateway_ports:
                env.update(AINATIVE_S6_GATEWAY_1=str(gateway_ports[0]), AINATIVE_S6_GATEWAY_2=str(gateway_ports[1]),
                           AINATIVE_S6_OUTPUT=str(report))
            else:
                env.pop("AINATIVE_S6_OUTPUT", None)
            subprocess.run([editor, "-projectPath", str(project), "-runTests", "-testPlatform", "PlayMode",
                            "-testResults", str(xml), "-logFile", str(report / "editor.log")],
                           env=env, cwd=ROOT, timeout=360, check=True)
            cases = ET.parse(xml).findall(".//test-case")
            required = {"LanguageSwitchRefreshesVisibleTextAndPreservesTheMatch",
                        "MenuStartsWithTheDefaultProfileInstalled", "ProfileSwitchBlocksNavigationUntilPreferencesAreInstalled",
                        "PublishedTurnWithThrowingStoreStillReturnsAnInstalledMatch",
                        "LeavingTurnStillAllowsConfirmationOfTheOriginalCommit",
                        "LoadingIsExclusiveUntilTheFirstContinuationCompletes", "RetryingContinuationCannotRaceAnotherTurn",
                        "SwitchingProfilesRetiresOldPreferenceCallbacks", "TrialCannotOverwriteTurnAfterRecordingStops",
                        "InstalledTurnSurvivesFailedContinuation", "UnknownContinuationIsConfirmedWithoutReinstalling",
                        "InvalidTurnAndExpiredRetryPreserveTheCurrentMatch",
                        "VirtualPointerRespectsHudAndPresentation", "DamageTrialRestoresPositionAndReplaysEachBranch",
                        "WinnerRestartSavesBeforeReset", "WinnerAutoReturnSavesBeforeLeaving",
                        "WinnerFailedRestartRetainsBoardUntilRetry", "BothModesStartFromMenuAndReleaseTheirWindows", "CatalogRequiresMatchingPlayerPlatform",
                        "FastPresentationMatchesActualOperations", "SlowPresentationMatchesActualOperations",
                        "BoardAndHudFinishMatchAndReleaseOnRestartAndUnload",
                        "MovementAndHitFeedbackUseRenderedFramesWithoutExtraTicks",
                        "FixedPumpRetainsDebtDuringPauseAndPublishesOrderedInputsOnce",
                        "FailedCandidatePreservesActiveFrameUntilSuccessfulReplacement",
                        "BrokenOldCleanupReleasesCandidateAndAllowsFreshStart",
                        "UiModuleOwnsHudAndReleasesResourcesOnDisconnect",
                        "MissingBoardReleasesHudAndAllowsNextConnection",
                        "LoadingDisconnectAndImmediateReattachKeepOnlyCurrentHud",
                        "SceneReloadReusesApplicationAndReplacesHudSession",
                        "HudWithoutMatchAllowsRetryWhenReadyAndRevokesCommandsOnDetach",
                        "DuplicateGapAndOldConnectionNeverReplayAnimations",
                        "ChangedPieceIdentityClosesBeforePublishingTick"}
            accepted = list(cases)
            if gateway_ports:
                required.add(remote_case)
            else:
                accepted = [case for case in cases if not (case.get("name") == remote_case and case.get("result") == "Skipped")]
            passed = {case.get("name") for case in cases if case.get("result") == "Passed"}
            if not required <= passed or any(case.get("result") != "Passed" for case in accepted):
                raise RuntimeError(f"Incomplete PlayMode acceptance, see {xml}")
            results["domainReload-" + reload] = sorted(passed)
            if not (report / "game-tick-2.png").is_file():
                raise RuntimeError(f"Missing Game view screenshot in {report}")
        cycles = output / "play-cycles.xml"
        subprocess.run([editor, "-projectPath", str(project), "-runTests", "-testPlatform", "EditMode",
                        "-testFilter", "PlayCycleTests", "-testResults", str(cycles), "-logFile",
                        str(output / "play-cycles.log")], cwd=ROOT, timeout=240, check=True)
        reentry = "TwoPlayEntriesCreateFreshSessionsAndReleaseOnBothExits"
        background = "UnfocusedMultiplayerClientIsConfiguredToKeepRunning"
        cases = ET.parse(cycles).findall(".//test-case")
        passed = {case.get("name") for case in cases if case.get("result") == "Passed"}
        if not {reentry, background} <= passed or any(case.get("result") != "Passed" for case in cases):
            raise RuntimeError(f"GridGame EditMode checks failed, see {cycles}")
        results["reentry"] = reentry
        results["runInBackground"] = background
    return results


def verify(output, gateway_ports=None):
    output.mkdir(parents=True, exist_ok=False)
    scene, commands = (output / name for name in ("grid.scenario.json", "grid.commands.json"))
    for path in (scene, commands):
        shutil.copyfile(DATA / path.name, path)
    subprocess.run(["dotnet", "restore", str(RUNNER), "--locked-mode"], cwd=ROOT, check=True)
    subprocess.run(["dotnet", "build", str(RUNNER), "-c", "Release", "--no-restore"], cwd=ROOT, check=True)
    runner = RUNNER / "bin/Release/net10.0/AiNative.Examples.Runner.dll"

    def cli(name, args, code, exit_code=0):
        proc = subprocess.run(["dotnet", str(runner), *args], cwd=ROOT, capture_output=True, timeout=60)
        (output / f"{name}.stdout.json").write_bytes(proc.stdout)
        (output / f"{name}.stderr.txt").write_bytes(proc.stderr)
        result = json.loads(proc.stdout)
        if proc.returncode != exit_code or result["code"] != code:
            raise RuntimeError(f"{name}: exit={proc.returncode}, code={result['code']}, see {output}")
        return result

    # Editor 只接收输入文件，无法读到尚未生成的 CLI 基线。
    play_tests = run_play_tests(output, gateway_ports)
    baseline = output / "cli.replay.json"
    run = cli("run", ["run", "--scenario", scene, "--seed", "42", "--commands", commands, "--replay-out", baseline], "RunCompleted")
    summary = {"unityProject": PROJECT.relative_to(ROOT).as_posix(),
               "inputs": {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in (scene, commands)},
               "seed": 42, "accepted": run["accepted"], "rejected": run["rejected"],
               "winner": run["observation"]["winner"], "playTests": play_tests, "comparisons": {}}
    ticks = [cp for cp in run["checkpoints"] if cp["result"]["kind"] == "tick"]
    summary["plugins"] = json.loads((PROJECT / "artifacts/unity-plugins.json").read_bytes())
    summary["tickHashes"] = {cp["runtime"]["tick"]: cp["stateHash"] for cp in ticks}
    if len(ticks) != 8 or (run["accepted"], run["rejected"], summary["winner"]) != (6, 1, "A"):
        raise RuntimeError("CLI did not complete the expected match")
    expected_count = len(run["checkpoints"]) + 1
    for reload in ("on", "off"):
        for speed in ("fast", "slow"):
            report = output / ("reload-" + reload)
            name = f"{reload}-{speed}"
            replay = report / f"play-{speed}.replay.json"
            compared = cli("compare-" + name, ["compare", "--expected", baseline, "--actual", replay], "HostTracesMatched")
            if compared["comparedCheckpoints"] != expected_count:
                raise RuntimeError(f"{name}: incomplete comparison")
            components = json.loads(replay.read_bytes())["initialSnapshot"]["environment"]["components"]
            for plugin in SIMULATION_PLUGINS:
                file = PROJECT / "Assets/Plugins/AiNative" / (plugin + ".dll")
                if components.get(plugin) != hashlib.sha256(file.read_bytes()).hexdigest():
                    raise RuntimeError(f"{name}: unexpected loaded assembly {plugin}")
            summary["comparisons"][name] = {"code": compared["code"], "checkpoints": compared["comparedCheckpoints"],
                "frames": json.loads((report / f"play-{speed}.frames.json").read_bytes())}

    # 只改变副本中的一个合法业务错误，验证比较能够发现仅结果不同的情况。
    editor = json.loads((output / "reload-on/play-fast.replay.json").read_bytes())
    summary["unityEnvironment"] = editor["initialSnapshot"]["environment"]
    summary["cliEnvironment"] = json.loads(baseline.read_bytes())["initialSnapshot"]["environment"]
    rejection = next(cp for cp in editor["checkpoints"] if any(
        not item["accepted"] for item in cp["result"].get("inputs", [])))
    rejection["result"]["inputs"][0]["error"] = "Blocked"
    changed = output / "changed-error.replay.json"
    changed.write_text(json.dumps(editor), encoding="utf-8")
    divergent = cli("compare-changed", ["compare", "--expected", baseline, "--actual", changed], "CheckpointMismatch", 3)
    if (divergent["location"]["operationIndex"] != rejection["operationIndex"]
            or divergent["divergence"][0]["path"] != "$.result.inputs[0].error"):
        raise RuntimeError("compare failed to locate the changed rejection")
    summary["negativeControl"] = {"code": divergent["code"], "operationIndex": rejection["operationIndex"],
                                  "tick": rejection["runtime"]["tick"], "difference": divergent["divergence"][0]}
    (output / "summary.json").write_bytes((json.dumps(summary, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
    print(f"{len(ticks)} ticks, {expected_count} checkpoints, all four PlayMode traces matched CLI. Evidence: {output}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "verify"))
    parser.add_argument("--output", type=Path, help="new evidence directory (required for verify)")
    args = parser.parse_args()
    if args.action == "verify" and args.output is None:
        parser.error("verify requires --output")
    prepare()
    if args.action == "verify":
        verify(args.output.resolve())


if __name__ == "__main__":
    main()
