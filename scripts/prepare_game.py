"""Prepare the pinned framework dependencies for a standalone game."""
import argparse
from pathlib import Path
import subprocess
import tempfile

from game_features import MANIFEST, staged
from game_native import native_files
from unity_packages import local_packages

FRAMEWORK = Path(__file__).resolve().parents[1]
ASSEMBLIES = ("AiNative.Core", "AiNative.Hosting", "System.Text.Json", "System.Text.Encodings.Web",
              "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces", "System.Runtime.CompilerServices.Unsafe")


def stage_dependencies(changes, features, additions):
    root = changes.root
    unity = root / "Unity"
    # 升级可能已经替换了旧包路径。提交文件前校验即将生效的清单。
    packages = local_packages(unity, dependencies=staged(changes, MANIFEST)["dependencies"])
    name = "com.ainative.unity"
    if packages.get(name) != FRAMEWORK / "packages" / name:
        raise ValueError(f"{name} must reference the game's Framework checkout.")

    plugins = Path("Unity/Assets/Plugins/Framework")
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
    managed = {name.casefold() + ".dll" for names in projects.values() for name in names}
    native = {"ainative_jolt.dll": "x86_64", "libainative_jolt.so": "x86_64", "libainative_jolt.dylib": "macOS"}
    for asset in (unity / "Assets").rglob("*"):
        filename = asset.name.casefold()
        expected = root / plugins
        if filename == "ainative.save.tools.dll":
            expected = expected / "Editor"
        if filename in managed and asset.parent != expected:
            raise ValueError(f"Duplicate managed Unity plugin: {asset}")
        if "physics" in features and filename in native and asset.parent != root / plugins / native[filename]:
            raise ValueError(f"Duplicate native Unity plugin: {asset}")

    if "physics" in features:
        rid, library, directory = native_files(FRAMEWORK)
        changes.write(plugins / native[library] / library, (directory / library).read_bytes(),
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
                folder = plugins / "Editor" if name == "AiNative.Save.Tools" else plugins
                changes.write(folder / dll, (output / dll).read_bytes(), adopt_existing=first_install)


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
