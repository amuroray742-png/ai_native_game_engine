"""Prepare the pinned framework dependencies for a standalone game."""
import argparse
from pathlib import Path
import subprocess
import tempfile

from game_features import MANIFEST, staged
from game_native import host_library, native_files
from unity_plugins import managed_layout, record_plugins, scan, verify_game
from unity_packages import local_packages

FRAMEWORK = Path(__file__).resolve().parents[1]
ASSEMBLIES = ("AiNative.Core", "AiNative.Hosting", "System.Text.Json", "System.Text.Encodings.Web",
              "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces", "System.Runtime.CompilerServices.Unsafe")


def managed_projects(root, features):
    projects = {"AiNative.Hosting": ASSEMBLIES}
    if (root / "Config/schema.json").exists():
        projects["AiNative.Config"] = ("AiNative.Config",)
    if "multiplayer" in features:
        projects["AiNative.Multiplayer.Protocol"] = ("AiNative.Multiplayer.Protocol", "Google.Protobuf")
    if "physics" in features:
        projects["AiNative.Physics.Jolt"] = ("AiNative.Physics", "AiNative.Physics.Jolt")
    if "localization" in features:
        projects["AiNative.Localization"] = ("AiNative.Localization",)
    if "save" in features:
        projects["AiNative.Save.Tools"] = ("AiNative.Save.Tools",)
        projects["AiNative.Save.Storage"] = ("AiNative.Save", "AiNative.Save.Storage")
    return projects


def layout(root, features, source=None):
    plugins = root / "Unity/Assets/Plugins/Framework"
    names = [name for group in managed_projects(root, features).values() for name in group]
    native = None
    if "physics" in features:
        rid, library = host_library()
        target = plugins / ("macOS" if rid == "osx-arm64" else "x86_64") / library
        native = (target, source or root / "artifacts/physics" / rid, rid)
    return managed_layout(plugins, names), native


def installed_plugins(root, features, *, player=None):
    return verify_game(root, *layout(root, features), player=player)


def record_installation(root, features):
    record_plugins(root / "Unity", *layout(root, features))


def stage_dependencies(changes, features, additions):
    root = changes.root
    unity = root / "Unity"
    # 升级可能已经替换了旧包路径。提交文件前校验即将生效的清单。
    packages = local_packages(unity, dependencies=staged(changes, MANIFEST)["dependencies"])
    name = "com.ainative.unity"
    if packages.get(name) != FRAMEWORK / "packages" / name:
        raise ValueError(f"{name} must reference the game's Framework checkout.")

    projects = managed_projects(root, features)
    directory = None
    if "physics" in features:
        rid, library, directory = native_files(FRAMEWORK)
    managed, native = layout(root, features, directory)
    scan(unity, managed, native)
    if native:
        changes.write(native[0].relative_to(root), (directory / library).read_bytes(),
                      adopt_existing="physics" in additions)
        for name in (library, "native-build.json", "Jolt-LICENSE.txt", "joltc-LICENSE.txt"):
            changes.write(Path("artifacts/physics") / rid / name, (directory / name).read_bytes(),
                          adopt_existing="physics" in additions)
    if "multiplayer" in features:
        subprocess.run(["dotnet", "restore", "src/AiNative.Server", "--locked-mode", "--disable-build-servers"],
                       cwd=FRAMEWORK, check=True)
    with tempfile.TemporaryDirectory(prefix="game-managed-") as temporary:
        for project, names in projects.items():
            source = FRAMEWORK / "src" / project
            output = Path(temporary) / project
            subprocess.run(["dotnet", "restore", str(source), "--locked-mode", "--disable-build-servers"],
                           cwd=FRAMEWORK, check=True)
            subprocess.run(["dotnet", "publish", str(source), "--no-restore", "--disable-build-servers",
                            "-c", "Release", "-o", str(output)],
                           cwd=FRAMEWORK, check=True)
            for name in names:
                dll = name + ".dll"
                first_install = ((project in ("AiNative.Save.Storage", "AiNative.Save.Tools") and "save" in additions) or
                                 (project == "AiNative.Localization" and "localization" in additions) or
                                 (project == "AiNative.Physics.Jolt" and "physics" in additions) or
                                 (project == "AiNative.Multiplayer.Protocol" and "multiplayer" in additions))
                changes.write(managed[name].relative_to(root), (output / dll).read_bytes(), adopt_existing=first_install)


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
