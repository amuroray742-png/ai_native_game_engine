"""Prepare the Unity Editor PhysicsSandbox project and verify it against the v2 CLI."""
import argparse
import hashlib
import json
import platform
from pathlib import Path
import shutil
import subprocess
import tempfile

from unity_grid import ROOT
from unity_packages import copy_verification_project, local_packages, verification_workspace


PROJECT = ROOT / "examples/unity/PhysicsSandbox"
RUNNER = ROOT / "examples/AiNative.Examples.Runner"
DATA = ROOT / "examples/data"
MANAGED = (
    "AiNative.Core", "AiNative.Hosting", "AiNative.Physics", "AiNative.Physics.Jolt",
    "AiNative.PhysicsSandbox", "AiNative.PhysicsSandbox.Hosting", "System.Text.Json",
    "System.Text.Encodings.Web", "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces",
    "System.Runtime.CompilerServices.Unsafe",
)


NETWORK = ("AiNative.Multiplayer.Protocol", "AiNative.PhysicsSandbox.Multiplayer.Protocol", "Google.Protobuf")


def copy(source, destination):
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not destination.exists() or destination.read_bytes() != source.read_bytes():
        shutil.copyfile(source, destination)


def prepare(*, desktop=True):
    local_packages(PROJECT)
    mac = platform.system() == "Darwin"
    native = ROOT / "artifacts/native" / ("osx-arm64" if mac else "win-x64")
    library = native / ("libainative_jolt.dylib" if mac else "ainative_jolt.dll")
    manifest = native / "native-build.json"
    if desktop:
        if not library.is_file():
            raise RuntimeError("Build the native Jolt bridge with python scripts/build_native.py first.")
        if hashlib.sha256(library.read_bytes()).hexdigest() != json.loads(manifest.read_bytes())["binaryHash"]:
            raise RuntimeError("Native library differs from its build manifest.")

    plugins = PROJECT / "Assets/Plugins"
    allowed = {name + ".dll" for name in (*MANAGED, *NETWORK)} | {"ainative_jolt.dll"}
    extra = {p.name for p in plugins.rglob("*.dll")} - allowed
    if extra:
        raise ValueError(f"Unexpected PhysicsSandbox plugins: {sorted(extra)}")
    with tempfile.TemporaryDirectory() as staging:
        published = Path(staging)
        for project in ("examples/AiNative.PhysicsSandbox.Hosting", "examples/AiNative.PhysicsSandbox.Multiplayer.Protocol",
                        "src/AiNative.Physics.Jolt"):
            subprocess.run(["dotnet", "restore", project, "--locked-mode"], cwd=ROOT, check=True)
            subprocess.run(["dotnet", "publish", project, "-c", "Release", "--no-restore", "-o", published],
                           cwd=ROOT, check=True)
        for name in (*MANAGED, *NETWORK):
            copy(published / (name + ".dll"), plugins / "AiNative" / (name + ".dll"))
    if not desktop:
        return
    copy(library, plugins / ("macOS" if mac else "x86_64") / library.name)
    assets = PROJECT / "Assets/StreamingAssets"
    copy(manifest, assets / manifest.name)
    for name in ("physics.scenario.json", "physics.commands.json"):
        copy(DATA / name, assets / name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "verify", "android"))
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    prepare(desktop=args.action != "android")
    if args.action == "android":
        if args.output is None:
            parser.error("android requires a new --output directory")
        report = args.output.resolve()
        report.mkdir(parents=True, exist_ok=False)
        project = copy_verification_project(PROJECT, verification_workspace(report))
        apk = report / "PhysicsSandbox.apk"
        subprocess.run(["unity", "run", str(project), "--timeout", "1800", "--format", "json",
                        "--log-file", str(report / "build.log"), "--no-tail", "--", "-buildTarget", "Android",
                        "-executeMethod", "AiNative.Examples.PhysicsPlay.Editor.PhysicsPlayerBuild.AndroidArena",
                        "-playerOutput", str(apk)], cwd=ROOT, check=True)
        print(apk)
    if args.action == "verify":
        if args.output is None:
            parser.error("verify requires a new --output directory")
        from verify_unity_physics import verify
        verify(args.output.resolve())


if __name__ == "__main__":
    main()
