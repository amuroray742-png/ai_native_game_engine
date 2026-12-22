"""Prepare the Unity Editor PhysicsSandbox project and verify it against the v2 CLI."""
import argparse
import json
import platform
from pathlib import Path
import shutil
import subprocess
import tempfile

from game_native import compatible_native
from input_config import prepare_input
from unity_plugins import managed_layout, publish_example
from localization import prepare_localization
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


SAVE = ("AiNative.Save", "AiNative.Save.Storage")
NETWORK = ("AiNative.Multiplayer.Protocol", "AiNative.PhysicsSandbox.Multiplayer.Protocol", "Google.Protobuf")


def copy(source, destination):
    destination.parent.mkdir(parents=True, exist_ok=True)
    if not destination.exists() or destination.read_bytes() != source.read_bytes():
        shutil.copyfile(source, destination)


def validate_desktop_bridge(native, library):
    message = (f"Incompatible Jolt bridge for {native.name}. Check ABI 5, dependencies and hash. "
               "Rebuild with python scripts/build_native.py before preparing Unity.")
    try:
        compatible = compatible_native(native, native.name, library)
    except (OSError, KeyError, TypeError, ValueError) as error:
        raise RuntimeError(message) from error
    if not compatible:
        raise RuntimeError(message)


def prepare(*, desktop=True):
    local_packages(PROJECT)
    mac = platform.system() == "Darwin"
    if desktop and (platform.system(), platform.machine().lower()) not in {
            ("Darwin", "arm64"), ("Windows", "amd64"), ("Windows", "x86_64")}:
        raise RuntimeError("Desktop PhysicsSandbox requires Windows x64 or macOS ARM64.")
    native = ROOT / "artifacts/native" / ("osx-arm64" if mac else "win-x64")
    library = native / ("libainative_jolt.dylib" if mac else "ainative_jolt.dll")
    manifest = native / "native-build.json"
    if desktop:
        validate_desktop_bridge(native, library.name)

    plugins = PROJECT / "Assets/Plugins"
    layout = managed_layout(plugins / "AiNative", (*MANAGED, *NETWORK, *SAVE, "AiNative.Input",
                                                  "AiNative.Localization", "AiNative.Save.Tools"))
    tool = layout["AiNative.Save.Tools"]
    destination = plugins / ("macOS" if mac else "x86_64") / library.name
    bridge = None
    if desktop:
        bridge = (destination, native, native.name)
    elif destination.exists():
        bridge = (destination, None, native.name)
    with publish_example(PROJECT, layout, bridge, player=None if desktop else "android"):
        with tempfile.TemporaryDirectory() as staging:
            published = Path(staging)
            for project in ("examples/AiNative.PhysicsSandbox.Hosting", "examples/AiNative.PhysicsSandbox.Multiplayer.Protocol",
                            "src/AiNative.Physics.Jolt", "src/AiNative.Save.Storage", "src/AiNative.Save.Tools"):
                subprocess.run(["dotnet", "restore", project, "--locked-mode"], cwd=ROOT, check=True)
                subprocess.run(["dotnet", "publish", project, "-c", "Release", "--no-restore", "-o", published],
                               cwd=ROOT, check=True)
            copy(published / tool.name, tool)
            for name in (*MANAGED, *NETWORK, *SAVE):
                copy(published / (name + ".dll"), plugins / "AiNative" / (name + ".dll"))
        prepare_input(PROJECT)
        prepare_localization(PROJECT, strict=True)
        if desktop:
            copy(library, destination)
    if not desktop:
        return
    assets = PROJECT / "Assets/StreamingAssets"
    copy(manifest, assets / manifest.name)
    for name in ("physics.scenario.json", "physics.commands.json"):
        copy(DATA / name, assets / name)


def remove_desktop_bridge(project):
    if project.resolve() == PROJECT.resolve():
        raise ValueError("Expected a disposable Android project")
    for relative in ("macOS/libainative_jolt.dylib", "x86_64/ainative_jolt.dll"):
        plugin = project / "Assets/Plugins" / relative
        if plugin.is_file():
            plugin.unlink()
            plugin.with_name(plugin.name + ".meta").unlink(missing_ok=True)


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
        # 桌面桥仅从本次 Android 隔离副本移除，保留开发工程的桌面部署。
        remove_desktop_bridge(project)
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
