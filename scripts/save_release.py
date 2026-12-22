"""Validate stored release evidence against one source commit and selected platforms."""
import hashlib
import json
import math
import re
import subprocess
import uuid
import xml.etree.ElementTree as ET

from check_unity_references import forbidden_player_dll
from verify_save_history import FIXTURES


EDITOR_CASES = {"LaunchWithReload", "LaunchWithoutReload", "FailedOpenStillConsultsExitOwner",
                "PlayWhileLockedAndRecover", "MissingRecoveryDirectoryCannotUnlockExit"}
PLAYER_HITS = {"upgrade": ["Load A", "Add point", "Save A"], "restart": ["Continue", "Load B"],
               "locked": ["Add point", "Cancel exit", "Retry"], "timing": []}
TARGETS = ("windows-x64", "macos-arm64", "linux-x64", "android", "ios")
REQUIRED = ("inputs.json", "isolation.json", "framework.txt", "editor.xml", "timing.json", "upgrade.log", "restart.log", "locked.log", "timing.log",
            "ordinary/assemblies.txt", "acceptance/assemblies.txt", "ordinary/launch.log",
            "ordinary/manifest.json", "ordinary/head-1", "ordinary/build.json", "acceptance/build.json")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def revision(folder):
    return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=folder, text=True).strip()


PROBES = {"Editor/SaveAcceptanceBuild.cs", "Editor/SaveEditorProbe/SaveEditorProbe.cs",
          "Editor/SaveEditorProbe/SaveEditorProbe.asmdef", "PlayerSave/SaveTiming.cs", "PlayerSave/SaveSample.cs",
          "PlayerSave/SaveSampleCodec.cs", "PlayerSave/SavePlayerProbe.cs"}


PROJECT_FILES = ("Packages/manifest.json", "Packages/packages-lock.json", "ProjectSettings/ProjectVersion.txt",
                 "ProjectSettings/EditorBuildSettings.asset")


def source_inputs(root, *, unity_import=False):
    changes = subprocess.check_output(["git", "status", "--porcelain", "-z", "--untracked-files=all"], cwd=root)
    for change in changes.split(b"\0"):
        # Unity creates this sidecar when importing the local package.
        if change and not (unity_import and change == b"?? packages/com.ainative.unitycore.save/package.json.meta"):
            raise ValueError("Clean checkout required for release evidence: " + change.decode(errors="replace"))
    paths = ["src", "packages", "templates", "tests/scaffold", "examples/data/save-history",
             "scripts/*save*.py", "scripts/game*.py", "scripts/new_game.py", "scripts/prepare_game.py",
             "examples/data/save-cases.jsonl", "examples/AiNative.Examples.Runner", "tests/AiNative.Save.Tests",
             "global.json", "Directory.Build.props", "Directory.Packages.props"]
    names = subprocess.check_output(["git", "ls-files", "-z", "--", *paths], cwd=root).decode().split("\0")
    return {name: digest(root / name) for name in names if name}


def project_inputs(project):
    assets = project / "Unity/Assets"
    files = {path.relative_to(assets).as_posix(): digest(path) for path in sorted(assets.rglob("*"))
             if path.suffix in (".asmdef", ".cs", ".dll", ".unity", ".rsp")}
    for name in PROJECT_FILES:
        files["Unity/" + name] = digest(project / "Unity" / name)
    return files


def input_digest(inputs):
    return hashlib.sha256(json.dumps(inputs, sort_keys=True).encode()).hexdigest()


def check_editor(path):
    editor = ET.parse(path).getroot()
    cases = editor.findall(".//test-case")
    if (editor.get("result") != "Passed" or editor.get("failed") != "0" or
            any(c.get("result") != "Passed" for c in cases) or
            sorted(c.get("fullname", "") for c in cases) != sorted("SaveEditorProbe." + n for n in EDITOR_CASES) or
            any(c.get("fullname") != "SaveEditorProbe." + c.get("name", "") for c in cases)):
        raise ValueError("Missing or failed Editor launch evidence")


def check_inventory(names):
    required = {"AiNative.Save.dll", "AiNative.Save.Storage.dll", "AiNative.UnityCore.Save.dll", "Game.PlayerSave.dll"}
    if not required.issubset(names) or any(forbidden_player_dll(n) for n in names):
        raise ValueError("Player assembly isolation")


def check_phase(path, phase, product):
    markers = [line for line in path.read_text(encoding="utf-8", errors="replace").splitlines()
               if line.startswith("SAVE_")]
    expected = ["SAVE_CODEC_OK", "SAVE_ROOT " + product + " saves/acceptance"]
    if phase == "upgrade":
        expected.append("SAVE_FROZEN_V1 " + digest(FIXTURES / "basic-v1.json"))
    expected.extend("SAVE_HIT " + hit for hit in PLAYER_HITS[phase])
    if phase == "timing":
        metrics = markers[len(expected):-1]
        if [row.split(" ", 1)[0] for row in metrics] != ["SAVE_PERF"] * 2 + ["SAVE_SCALE"] * 4:
            raise ValueError("Missing point scale measurements or timing samples")
        expected.extend(metrics)
    if markers != expected + ["SAVE_OK " + phase]:
        raise ValueError("Missing Player evidence or unexpected markers for " + phase)
    return [json.loads(row[10:]) for row in markers if row.startswith("SAVE_PERF ")]


def timing_report(folder):
    timing = json.loads((folder / "timing.json").read_bytes())
    measured = [json.loads(line[10:]) for line in (folder / "timing.log").read_text(errors="replace").splitlines()
                if line.startswith("SAVE_PERF ")]
    if not isinstance(timing, list) or any(not isinstance(item, dict) for item in timing) or measured != timing:
        raise ValueError("Timing rows must match Player output")
    if [item["mode"] for item in timing] != ["full", "incremental"] or any(item["samples"] != 200 for item in timing):
        raise ValueError("Invalid timings")
    scale = [json.loads(line[11:]) for line in (folder / "timing.log").read_text(errors="replace").splitlines()
             if line.startswith("SAVE_SCALE ")]
    if ([item["points"] for item in scale] != [1, 8, 32, 64] or
            any(item["samples"] != 40 or item["bytesPerPoint"] != 262144 for item in scale)):
        raise ValueError("Missing point scale measurements")
    for item in timing + scale:
        durations = ("publishMs",) if item in scale else ("endToEndMs", "applyMs")
        for key in ("captureMs", "captureAllocationBytes", *durations):
            values = item.get(key)
            if (not isinstance(values, list) or len(values) != 3 or
                    any(type(x) not in (float, int) or not math.isfinite(x) for x in values) or sorted(values) != values):
                raise ValueError("Invalid percentiles for " + key)
            if key == "captureAllocationBytes" and values[0] <= 0:
                item[key] = None
            elif values[0] < 0 or values[1] == 0:
                raise ValueError("Invalid timing for " + key)
        for key in ("queueDepth", "writeBytes", "sampledManagedPeakBytes"):
            if type(item.get(key)) is not int or item[key] < 0 or (key != "queueDepth" and not item[key]):
                raise ValueError("Invalid counter " + key)
        if item in scale:
            continue
        item["withinObservationTargets"] = (item["captureMs"][1] <= 2 and item["applyMs"][1] <= 2
                                            and item["endToEndMs"][1] <= 250)
    return timing, scale


def player_binaries(directory, target):
    if target == "windows-x64":
        return directory / "Game.exe", directory / "GameAssembly.dll"
    if target == "macos-arm64":
        import plistlib
        contents = directory / "Game.app/Contents"
        name = plistlib.loads((contents / "Info.plist").read_bytes())["CFBundleExecutable"]
        if not re.fullmatch(r"[A-Za-z0-9_.-]+", name) or name in (".", ".."):
            raise ValueError("Invalid Player executable")
        return contents / "MacOS" / name, contents / "Frameworks/GameAssembly.dylib"
    raise ValueError("Unsupported Player target")


def player_report(project, *, target="windows-x64"):
    if target not in ("windows-x64", "macos-arm64"):
        raise ValueError("Unsupported Player target")
    archived = (project / "framework.txt").is_file()
    folder = project if archived else project / "TestResults"
    if archived:
        index = json.loads((folder / "archive.json").read_bytes())
        for name in REQUIRED:
            if index.get(name) != digest(folder / name):
                raise ValueError("Missing or changed Player evidence " + name)
    sha = (folder / "framework.txt").read_text(encoding="ascii").strip()
    if not re.fullmatch("[a-f0-9]{40}", sha) or (not archived and revision(project / "Framework") != sha):
        raise ValueError("Framework revision does not match the tested source")
    inputs = json.loads((folder / "inputs.json").read_bytes())
    if not archived and (source_inputs(project / "Framework", unity_import=True) != inputs["source"] or
                         project_inputs(project) != inputs["project"]):
        raise ValueError("Changed Framework or generated Player inputs")
    if (any("Unity/" + name not in inputs["project"] for name in PROJECT_FILES) or
            any(not re.fullmatch("[0-9a-f]{64}", value) for files in (inputs["source"], inputs["project"])
                for value in files.values())):
        raise ValueError("Incomplete or malformed project input fingerprints")
    for path in PROBES:
        if inputs["project"][path] != inputs["source"]["tests/scaffold/" + path.split("/")[-1]]:
            raise ValueError("Wrong probe source: " + path)
    isolation = json.loads((folder / "isolation.json").read_bytes())
    product = isolation["acceptance"]
    if (not re.fullmatch("SaveProbe-[a-f0-9]{32}", product) or
            not re.fullmatch("SaveSmoke-[a-f0-9]{32}", isolation["ordinary"]) or
            isolation["protectedPhases"] != list(PLAYER_HITS)):
        raise ValueError("Incomplete root isolation evidence")
    check_editor(folder / "editor.xml")
    identities = {}
    for build in ("ordinary", "acceptance"):
        inventory = folder / build / "assemblies.txt"
        names = inventory.read_text().splitlines()
        check_inventory(names)
        result = json.loads((folder / build / "build.json").read_bytes())
        if (result["revision"] != sha or result["kind"] != build or result["target"] != target
                or result["inputs"] != digest(folder / "inputs.json") or result["product"] != isolation[build]
                or result["probe"] is not (build == "acceptance")
                or result["inventory"] != digest(inventory) or not re.fullmatch("[0-9a-f]{64}", result["assembly"])
                or not re.fullmatch("[0-9a-f]{64}", result["executable"])):
            raise ValueError("Wrong build identity for " + build)
        if not re.fullmatch("[0-9a-f]{64}", result["settings"]):
            raise ValueError("Missing Player settings")
        if not archived and build == "acceptance" and result["settings"] != digest(project / "Unity/ProjectSettings/ProjectSettings.asset"):
            raise ValueError("Changed Player settings")
        if not archived:
            executable, assembly = player_binaries(folder / build, target)
            if result["assembly"] != digest(assembly) or result["executable"] != digest(executable):
                raise ValueError("Changed Player binaries")
        identities[build] = result["assembly"]
    if identities["ordinary"] == identities["acceptance"]:
        raise ValueError("The ordinary and acceptance builds must be distinct")
    ordinary = folder / "ordinary"
    launch = (ordinary / "launch.log").read_text(errors="replace")
    manifest = ordinary / "manifest.json"
    commit = json.loads(manifest.read_bytes())
    key = digest(manifest).upper().encode()
    if ("Initialize engine version" not in launch or "SAVE_CODEC_OK" in launch or "Unhandled Exception" in launch
            or commit["profile"] != "player" or commit["revision"] != 1 or not uuid.UUID(commit["id"]).int
            or (ordinary / "head-1").read_bytes() != key + hashlib.sha256(key).hexdigest().upper().encode()):
        raise ValueError("Ordinary Player startup or initial profile failed")
    for phase in PLAYER_HITS:
        check_phase(folder / f"{phase}.log", phase, product)
    timing, scale = timing_report(folder)
    return {"revision": sha, "modes": ["reload-on", "reload-off"], "builds": list(identities),
            "inputs": input_digest(inputs["source"]), "isolation": isolation,
            "assemblies": identities, "ordinaryCommit": commit["id"], "timing": timing, "scale": scale}


def commit_id(text):
    value = uuid.UUID(text)
    if not value.int:
        raise ValueError("Empty commit ID")
    return value


def check_observation(name, record):
    if name in ("suspend", "terminate", "power-loss"):
        if (commit_id(record["reopened"]) != commit_id(record["acknowledged"])
                or record["awards"] != 1 or type(record["awards"]) is not int):
            raise ValueError("Progress or reward mismatch for " + name)
        if name == "power-loss" and record["durability"] != "Strong":
            raise ValueError("Power-loss evidence must use Strong")
    elif name == "disk-full":
        if (record["status"] != "InsufficientSpace" or record["injected"] is not False
                or commit_id(record["reopened"]) != commit_id(record["before"])
                or commit_id(record["retry"]) == commit_id(record["before"])):
            raise ValueError("Expected a real full volume, intact original and successful retry")
    elif name == "player":
        if (record["ordinaryStarted"] is not True or record["toolsPresent"] is not False
                or record["probePresent"] is not False or record["restart"] != {"a": 8, "b": 12, "best": 12, "continue": "story/a"}):
            raise ValueError("Incomplete Player round trip")
    elif name == "allocation":
        for mode in ("full", "incremental"):
            values = record[mode]
            if (not isinstance(values, list) or len(values) != 200 or not any(values)
                    or any(type(x) is not int or x < 0 for x in values)):
                raise ValueError("Expected 200 measured allocation samples for " + mode)


def device_records(folder, report, target, checks, expected_build):
    results = {}
    build = expected_build
    for name in checks:
        if not folder or not (folder / target / (name + ".json")).is_file():
            report["unverified"].append(f"{target}/{name}")
            continue
        directory = folder / target
        path = directory / (name + ".json")
        info = json.loads(path.read_bytes())
        if (info["target"] != target or info["check"] != name or info["revision"] != report["commit"]
                or not isinstance(info["device"], str) or not info["device"].strip()
                or not re.fullmatch("[0-9a-f]{64}", info["assembly"])):
            raise ValueError(f"Mismatched device or revision in {path}")
        artifact = directory / (name + ".log")
        if not artifact.stat().st_size or digest(artifact) != info["logSha256"]:
            raise ValueError(f"Changed device log {artifact}")
        if name != "allocation":
            build = build or info["assembly"]
            if info["assembly"] != build:
                raise ValueError("Inconsistent release build for " + target)
        elif info["assembly"] != report["windowsPlayer"]["assemblies"]["acceptance"]:
            raise ValueError("Allocation trace is not from the measured build")
        check_observation(name, info["observed"])
        results[name] = dict(info, recordSha256=digest(path))
    return results


def assess(report, project, targets, durability, devices):
    report["targets"] = list(dict.fromkeys(targets or ["windows-x64"]))
    report["durability"] = durability
    report["deviceEvidence"] = {}
    if project:
        evidence = player_report(project.resolve())
        report["windowsPlayer"] = evidence
        if evidence["revision"] != report["commit"]:
            report["unverified"].append("Windows Player tested at a different revision")
        elif evidence["inputs"] != report["inputs"]:
            raise ValueError("Player source inputs differ from the release checkout")
        for row in evidence["timing"]:
            if not row["withinObservationTargets"]:
                report.setdefault("performanceWarnings", []).append("Windows P95 observation target exceeded for " + row["mode"])
        for row in evidence["scale"]:
            if row["captureMs"][1] > 2 or row["publishMs"][1] > 250:
                report.setdefault("performanceWarnings", []).append(f"Windows P95 observation target exceeded at {row['points']} points")
        if any(row["captureAllocationBytes"] is None for row in evidence["timing"]):
            report["deviceEvidence"]["windows-benchmark"] = device_records(
                devices, report, "windows-x64", ["allocation"], None)
    else:
        report["unverified"].append("Windows Editor and Windows IL2CPP baseline require --player-project")
    if durability == "strong":
        # The two current store implementations reject Strong before publishing.
        report["unverified"].append("The current stores reject Durability.Strong")
    else:
        report["skipped"].append("Strong durability and controlled power loss are outside this normal-save claim")
    for target in report["targets"]:
        checks = ["disk-full", "suspend", "terminate"]
        if durability == "strong":
            checks.append("power-loss")
        build = None
        if target != "windows-x64":
            checks.append("player")
        elif project:
            build = report["windowsPlayer"]["assemblies"]["ordinary"]
        report["deviceEvidence"][target] = device_records(devices, report, target, checks, build)
    report["skipped"].extend("Not targeted: " + target for target in TARGETS if target not in report["targets"])
