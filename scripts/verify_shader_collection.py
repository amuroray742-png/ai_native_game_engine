"""Verify shader collection in an isolated AssetsDemo; never change the user's content."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET

from unity_packages import copy_verification_project, verification_workspace
from verify_unity_assets import check_native_leaks

ROOT = Path(__file__).resolve().parents[1]
LIFETIME_TESTS = {
    "ImmediateRelease", "CancelAfterFirstWarmup", "CloseOwnerAfterFirstWarmup", "ShutdownAfterWarmup",
    "ForceDuringClose", "RestartDuringClose", "ConcurrentWarmupsAndReload", "RetireDuringModuleStart",
    "HeldBatchReusedUntilLastClose",
}
COLLECTION_TESTS = {
    "ActualUrpFramesRecordRuntimeKeywordsAndSurvivePlayTransition",
    "AutoConflictFailsWithoutPublishingAnAsset", "CompletedCandidateStillChecksExclusions",
    "MissingRecordingFailsAndSessionCannotBeNested", "RecordingsAndManualDeclarationsMergeAndDeduplicate",
    "StaleRecordedPassIsReportedInsteadOfClaimedAsCoverage", "StaticScanGeneratesWithoutManualDeclarations",
    "TargetContextCannotRewriteAnExplicitRequirement", "TargetContextCompletesCandidatesWithoutEditingTheRecording",
}


def install_lifetime_tests(project):
    # 单独的测试程序集仅存在于隔离工程，不改变交付包或示例 Player。
    folder = project / "Assets/ShaderLifetimeTests"
    folder.mkdir()
    shutil.copyfile(ROOT / "scripts/unity/ShaderLifetimeTests.cs", folder / "ShaderLifetimeTests.cs")
    assembly = {"name": "ShaderLifetimeTests", "autoReferenced": False,
                "references": ["AiNative.UnityCore", "AiNative.UnityCore.TestSupport",
                               "AiNative.UnityCore.Assets", "UniTask"],
                "optionalUnityReferences": ["TestAssemblies"]}
    (folder / "ShaderLifetimeTests.asmdef").write_text(json.dumps(assembly, indent=2), encoding="utf-8")


def lifetime_result(xml):
    root = ET.parse(xml).getroot()
    cases = list(root.iter("test-case"))
    if (root.get("result") != "Passed" or len(cases) != len(LIFETIME_TESTS) or
            {case.get("methodname") for case in cases} != LIFETIME_TESTS or
            any(case.get("result") != "Passed" for case in cases)):
        raise RuntimeError(f"Missing, skipped or failed shader lifetime test: {xml}")
    return dict(root.attrib)


def collection_outputs(source):
    outputs = {}
    for path in source.glob("*/warmup.json"):
        evidence = json.loads(path.read_bytes())
        catalog = json.loads((path.parent / "catalog.json").read_bytes())
        count = evidence.get("variants")
        backend = evidence.get("backend")
        if (evidence.get("warmedUp") is not True or evidence.get("unloaded") is not True or
                type(count) is not int or count <= 0 or not catalog.get("Platform") or
                evidence.get("platform") != catalog["Platform"] or not path.parent.name.startswith(f"{backend}-")):
            raise RuntimeError(f"Incomplete shader warmup or platform mismatch: {path}")
        if backend in outputs:
            raise RuntimeError(f"Duplicate shader warmup for {backend}")
        outputs[backend] = (path.parent, evidence, catalog)
    if set(outputs) != {"Builtin", "ScriptableBuildPipeline"}:
        raise RuntimeError(f"Expected one shader warmup per backend, found {list(outputs)}")
    return outputs


def archive_collection(source, destination):
    collection_outputs(source)
    # 两次域重载共用一个隔离工程。移出本轮产物，防止下次复用前一轮的证据。
    shutil.move(source, destination)


def verify(output):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / "examples/unity/AssetsDemo", workspace)
    install_lifetime_tests(project)
    cli = shutil.which("unity")
    if not cli:
        raise RuntimeError("Unity CLI is required")
    sources = {}
    for base in (workspace / "packages", project / "Assets", project / "Packages", project / "ProjectSettings"):
        for path in sorted(base.rglob("*")):
            if path.is_file() and "StreamingAssets" not in path.parts:
                sources[str(path.relative_to(workspace))] = hashlib.sha256(path.read_bytes()).hexdigest()
    (output / "sources.json").write_text(json.dumps(sources, indent=2), encoding="utf-8")

    def run(label, arguments):
        log = output / (label + ".log")
        command = [cli, *map(str, arguments), "--", "-logFile", str(log)]
        print(label, flush=True)
        result = subprocess.run(command, cwd=ROOT, capture_output=True, timeout=1000)
        (output / (label + ".stdout.json")).write_bytes(result.stdout)
        (output / (label + ".stderr.txt")).write_bytes(result.stderr)
        if result.returncode:
            raise RuntimeError(f"{label} failed ({result.returncode}); see {output}")
        check_native_leaks(log)

    def method(label, name):
        # Unity run 将 -- 之后的所有参数转交 Editor。
        log = output / (label + ".log")
        command = [cli, "run", str(project), "--timeout", "900", "--no-tail", "--format", "json",
                   "--", "-executeMethod", name, "-logFile", str(log)]
        result = subprocess.run(command, cwd=ROOT, capture_output=True, timeout=1000)
        (output / (label + ".stdout.json")).write_bytes(result.stdout)
        (output / (label + ".stderr.txt")).write_bytes(result.stderr)
        if result.returncode:
            raise RuntimeError(f"{label} failed; see {output}")
        check_native_leaks(log)

    method("configure", "AssetsDemoSetup.ConfigureBuildSettings")
    method("fixture", "ShaderProbeSetup.Create")
    summary = {}
    for mode in ("On", "Off"):
        method("reload-" + mode, "AssetsDemoSetup.Reload" + mode)
        label = "collection-reload-" + mode
        xml = output / (label + ".xml")
        run(label, ["test", project, "--mode", "EditMode", "--filter", "AssetShader",
                    "--output", xml, "--timeout", "900", "--format", "json"])
        result = ET.parse(xml).getroot()
        actual = list(result.iter("test-case"))
        if (result.get("result") != "Passed" or int(result.get("failed", 0)) or
                int(result.get("skipped", 0)) or int(result.get("passed", 0)) != len(actual) or
                len(actual) != len(COLLECTION_TESTS) or {case.get("methodname") for case in actual} != COLLECTION_TESTS or
                any(case.get("result") != "Passed" for case in actual)):
            raise RuntimeError("The actual AssetsDemo collection tests must pass, not be skipped")
        summary[mode] = dict(result.attrib)
        archive = output / ("artifacts-" + mode)
        archive_collection(project / "TestResults/ShaderAutoVerification", archive)
        for report in sorted(archive.glob("*/warmup.json")):
            backend = json.loads(report.read_bytes())["backend"]
            label = f"lifetime-{backend}-reload-{mode}"
            xml = output / (label + ".xml")
            content = project / "TestResults/ShaderLifetime"
            shutil.copytree(report.parent, content)
            run(label, ["test", project, "--mode", "PlayMode", "--filter", "ShaderLifetimeTests",
                        "--output", xml, "--timeout", "900", "--format", "json"])
            summary[label] = lifetime_result(xml)
            shutil.rmtree(content)
    (output / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    verify(parser.parse_args().output.resolve())
