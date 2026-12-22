"""Isolated Windows UnityCore/Assets validation; preserves logs, XML and source hashes."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET

from unity_packages import copy_verification_project, verification_workspace

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "examples/unity/AssetsDemo"


def check_native_leaks(log_path):
    # Unity 测试工具可能在原生关闭阶段输出此日志之前就报告 Passed。
    # 检查完整进程日志，包括退出末尾。
    text = log_path.read_text(encoding="utf-8", errors="replace")
    if "JobTempAlloc" in text or "TLS Allocator ALLOC_TEMP" in text:
        raise RuntimeError(f"Native temporary allocation warning: {log_path}")
    for line in text.splitlines():
        if "Internal error communicating with the shader compiler process" in line:
            raise RuntimeError(f"UnityShaderCompiler failure in {log_path}: {line}")


def is_expected_injection(result, stage):
    first_line = result["message"].partition("\n")[0].rstrip("\r")
    return result["success"] is False and first_line == (
        "System.InvalidOperationException: Injected AssetsDemo failure at " + stage)


def verify(output, players, backend="sbp", baseline_fixture=False, renderer="forward", demo_only=False):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(PROJECT, workspace)
    if baseline_fixture:
        fixture = subprocess.check_output(["git", "show", "HEAD:examples/unity/AssetsDemo/Assets/ResourceGroups.asset"], cwd=ROOT)
        (project / "Assets/ResourceGroups.asset").write_bytes(fixture)
        (output / "fixture-source.asset").write_bytes(fixture)
    cli = shutil.which("unity")
    if not cli:
        raise RuntimeError("Install Unity CLI before running verification")
    fingerprints = {}
    for base in (ROOT / "packages/com.ainative.unitycore", ROOT / "packages/com.ainative.unitycore.assets",
                 ROOT / "packages/com.ainative.unitycore.ui", PROJECT / "Assets", PROJECT / "Packages"):
        for path in sorted(base.rglob("*")):
            if path.is_file() and "StreamingAssets" not in path.parts:
                fingerprints[str(path.relative_to(ROOT))] = hashlib.sha256(path.read_bytes()).hexdigest()
    (output / "sources.json").write_text(json.dumps(fingerprints, indent=2), encoding="utf-8")

    def run(label, arguments, timeout=900):
        command = [cli, *map(str, arguments)]
        with (output / "commands.jsonl").open("a", encoding="utf-8") as log:
            log.write(json.dumps(command) + "\n")
        print(label, flush=True)
        result = subprocess.run(command, cwd=ROOT, capture_output=True, timeout=timeout)
        (output / (label + ".stdout.json")).write_bytes(result.stdout)
        (output / (label + ".stderr.txt")).write_bytes(result.stderr)
        if result.returncode:
            raise RuntimeError(f"{label} failed ({result.returncode}); inspect preserved logs in {output}")
        check_native_leaks(output / (label + ".log"))

    def method(label, name):
        run(label, ["run", project, "--timeout", "800", "--log-file", output / (label + ".log"),
                    "--no-tail", "--format", "json", "--", "-executeMethod", name])

    method("select-renderer", "ExampleUrpSetup.ForwardPlus" if renderer == "forward-plus" else "ExampleUrpSetup.Forward")
    method("shader-fixture", "ShaderProbeSetup.Create")

    # 即使开发检出中已有构建内容，也在隔离环境中从源资源重新构建。
    content = project / "Assets/StreamingAssets/AiNativeAssets"
    if content.exists():
        shutil.move(content, output / "copied-development-content")
    summary = {}
    backends = ("builtin", "sbp") if backend == "both" else (backend,)
    for content_backend in backends:
        method("content-" + content_backend, "AssetsDemoSetup.BuildContent" + ("Sbp" if content_backend == "sbp" else "Builtin"))
        shutil.copytree(content, output / ("content-" + content_backend))
        for reload in ("On", "Off"):
            method(content_backend + "-reload-" + reload, "AssetsDemoSetup.Reload" + reload)
            for mode in (("EditMode",) if demo_only else ("PlayMode", "EditMode")):
                label = content_backend + "-" + mode + "-reload-" + reload
                xml = output / (label + ".xml")
                run(label, ["test", project, "--mode", mode, "--filter",
                            "AiNative.UnityCore.AssetsDemoTests" if demo_only else "AiNative.UnityCore",
                            "--output", xml, "--timeout", "800", "--format", "json", "--", "-logFile", output / (label + ".log")])
                cases = ET.parse(xml).findall(".//test-case")
                if not cases or any(case.get("result") != "Passed" for case in cases):
                    raise RuntimeError(f"Failed or empty test report: {xml}")
                if mode == "PlayMode":
                    required = {"CancelDuringFirstRentSkipsRemainingComponents", "CloseDuringFirstReturnSkipsRemainingComponents",
                                "ClosingFromUpdateStopsTheCurrentSnapshot", "ClosingFromTimerStopsTheCurrentSnapshot"}
                    missing = required - {case.get("name") for case in cases}
                    if missing:
                        raise RuntimeError(f"Missing shutdown coverage in {xml}: {sorted(missing)}")
                summary[label] = len(cases)
        if players:
            for player_backend in (("Il2Cpp",) if demo_only else ("Mono", "Il2Cpp")):
                label = content_backend + "-" + player_backend
                entry = "AssetsDemoSetup.Build" + player_backend + ("Standard" if content_backend == "sbp" else "")
                method("build-" + label, entry)
                executable = workspace / "TestResults/assets-players" / player_backend / "AssetsDemo.exe"
                deployed = executable.parent / "AssetsDemo_Data/StreamingAssets/AiNativeAssets"
                catalog = json.loads((deployed / "catalog.json").read_bytes())
                expected = {"catalog.json", *(bundle["Name"] for bundle in catalog["Bundles"])}
                actual = {path.name for path in deployed.iterdir()}
                if actual != expected:
                    raise RuntimeError(f"Unexpected Player runtime files: {actual ^ expected}")
                (output / (label + "-runtime-files.json")).write_text(json.dumps(sorted(actual), indent=2), encoding="utf-8")
                result_path = output / (label + "-smoke.json")
                command = [str(executable), "-batchmode", "-force-d3d11", "-assetsSmoke", "-assetsShaderProbe", "-assetsResult", str(result_path), "-logFile", str(output / (label + "-player.log"))]
                creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
                subprocess.run(command, cwd=executable.parent, check=True, timeout=90, creationflags=creationflags)
                check_native_leaks(output / (label + "-player.log"))
                result = json.loads(result_path.read_bytes())
                if not result["success"]:
                    raise RuntimeError(str(result))
                if not result_path.with_suffix(".shader.png").is_file():
                    raise RuntimeError("Shader pixel verification did not produce its screenshot")
                summary[label] = result
                for stage in ("after-start", "after-first-load"):
                    failure_path = output / (label + "-failure-" + stage + ".json")
                    failure_log = output / (label + "-failure-" + stage + ".log")
                    command = [str(executable), "-batchmode", "-force-d3d11", "-assetsSmoke",
                               "-assetsFailAt", stage, "-assetsResult", str(failure_path), "-logFile", str(failure_log)]
                    failed = subprocess.run(command, cwd=executable.parent, timeout=90, creationflags=creationflags)
                    check_native_leaks(failure_log)
                    if failed.returncode != 1 or not failure_path.is_file():
                        raise RuntimeError(f"Expected Player failure at {stage}, exit={failed.returncode}")
                    failure_result = json.loads(failure_path.read_bytes())
                    if not is_expected_injection(failure_result, stage):
                        raise RuntimeError(f"Unexpected Player failure result at {stage}: {failure_result}")
                    summary[label + "-failure-" + stage] = {"exitCode": failed.returncode, "result": failure_result}
                destroyed_path = output / (label + "-destroy.json")
                destroyed_log = output / (label + "-destroy.log")
                command = [str(executable), "-batchmode", "-force-d3d11", "-assetsSmoke",
                           "-assetsDestroyAfterFirstLoad", "-assetsResult", str(destroyed_path),
                           "-logFile", str(destroyed_log)]
                destroyed = subprocess.run(command, cwd=executable.parent, timeout=90, creationflags=creationflags)
                check_native_leaks(destroyed_log)
                if destroyed.returncode or not destroyed_path.is_file():
                    raise RuntimeError(f"AssetsDemo destruction smoke failed ({destroyed.returncode})")
                destroy_result = json.loads(destroyed_path.read_bytes())
                if not destroy_result["success"] or "destruction cancelled work" not in destroy_result["message"]:
                    raise RuntimeError(f"Unexpected destruction result: {destroy_result}")
                summary[label + "-destroy"] = destroy_result
    (output / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(json.dumps(summary), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New evidence directory (never overwritten)")
    parser.add_argument("--players", action="store_true", help="Also build and smoke Windows Mono Development and IL2CPP Players")
    parser.add_argument("--backend", choices=("sbp", "builtin", "both"), default="sbp", help="Content backends to verify; each selected backend also builds Players when requested")
    parser.add_argument("--baseline-fixture", action="store_true", help="Use the committed groups fixture only inside the isolated copy; keep local configuration edits untouched")
    parser.add_argument("--renderers", choices=("forward", "forward-plus", "both"), default="forward", help="URP renderer acceptance matrix")
    parser.add_argument("--demo-only", action="store_true", help="Run the interactive assets demo Editor tests and, with --players, the Windows IL2CPP Player matrix")
    args = parser.parse_args()
    if args.renderers == "both":
        args.output.mkdir(parents=True, exist_ok=False)
        for renderer in ("forward", "forward-plus"):
            verify((args.output / renderer).resolve(), args.players, args.backend, args.baseline_fixture, renderer, args.demo_only)
    else:
        verify(args.output.resolve(), args.players, args.backend, args.baseline_fixture, args.renderers, args.demo_only)
