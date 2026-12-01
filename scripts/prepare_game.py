"""Prepare the pinned framework dependencies for a standalone game."""
import argparse
from pathlib import Path
import subprocess
import tempfile

from game_features import CORE, NETWORK
from game_native import native_files
from unity_packages import local_packages

FRAMEWORK = Path(__file__).resolve().parents[1]
ASSEMBLIES = ("AiNative.Core", "AiNative.Hosting", "System.Text.Json", "System.Text.Encodings.Web",
              "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces", "System.Runtime.CompilerServices.Unsafe")


def stage_dependencies(changes, features, *, installing_network=False):
    root = changes.root
    unity = root / "Unity"
    packages = local_packages(unity)
    expected = ["com.ainative.unity"]
    if "multiplayer" in features and not installing_network:
        expected.extend((CORE, NETWORK))
    for name in expected:
        if packages.get(name) != FRAMEWORK / "packages" / name:
            raise ValueError(f"{name} must reference the game's Framework checkout.")

    plugins = Path("Unity/Assets/Plugins/Framework")
    projects = {"AiNative.Hosting": ASSEMBLIES}
    if "multiplayer" in features:
        projects["AiNative.Multiplayer.Protocol"] = ("AiNative.Multiplayer.Protocol", "Google.Protobuf")
    if "physics" in features:
        projects["AiNative.Physics.Jolt"] = ("AiNative.Physics", "AiNative.Physics.Jolt")
    managed = {name.casefold() + ".dll" for names in projects.values() for name in names}
    native = {"ainative_jolt.dll", "libainative_jolt.so"} if "physics" in features else set()
    for asset in (unity / "Assets").rglob("*"):
        filename = asset.name.casefold()
        if filename in managed and asset.parent != root / plugins:
            raise ValueError(f"Duplicate managed Unity plugin: {asset}")
        if filename in native and asset.parent != root / plugins / "x86_64":
            raise ValueError(f"Duplicate native Unity plugin: {asset}")

    if "physics" in features:
        rid, library, directory = native_files(FRAMEWORK)
        changes.write(plugins / "x86_64" / library, (directory / library).read_bytes())
        for name in (library, "native-build.json", "Jolt-LICENSE.txt", "joltc-LICENSE.txt"):
            changes.write(Path("artifacts/physics") / rid / name, (directory / name).read_bytes())
    if "multiplayer" in features:
        subprocess.run(["dotnet", "restore", "src/AiNative.Server", "--locked-mode"], cwd=FRAMEWORK, check=True)
    with tempfile.TemporaryDirectory(prefix="game-managed-") as temporary:
        for project, names in projects.items():
            source = FRAMEWORK / "src" / project
            output = Path(temporary) / project
            subprocess.run(["dotnet", "restore", str(source), "--locked-mode"], cwd=FRAMEWORK, check=True)
            subprocess.run(["dotnet", "publish", str(source), "--no-restore", "-c", "Release", "-o", str(output)],
                           cwd=FRAMEWORK, check=True)
            for name in names:
                dll = name + ".dll"
                changes.write(plugins / dll, (output / dll).read_bytes())


def prepare(unity):
    from game import configure
    if unity.name != "Unity":
        raise ValueError("Pass the standalone game's Unity directory.")
    configure(unity.parent, None)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("unity_project", type=Path)
    try:
        prepare(parser.parse_args().unity_project.resolve())
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Could not prepare Unity: {error}\n")
