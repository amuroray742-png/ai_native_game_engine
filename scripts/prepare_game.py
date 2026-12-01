"""Prepare the pinned framework DLLs used by Unity. Run after cloning or upgrading."""
import argparse
import filecmp
from pathlib import Path
import shutil
import subprocess
import tempfile


from unity_packages import local_packages

FRAMEWORK = Path(__file__).resolve().parents[1]
# Mono supplies the other netstandard facades. These are the runtime assemblies
# needed by Core and Hosting on the template's Unity Editor version.
ASSEMBLIES = ("AiNative.Core", "AiNative.Hosting", "System.Text.Json", "System.Text.Encodings.Web",
              "System.IO.Pipelines", "Microsoft.Bcl.AsyncInterfaces", "System.Runtime.CompilerServices.Unsafe")


def prepare(unity):
    project = FRAMEWORK / "src/AiNative.Hosting/AiNative.Hosting.csproj"
    name = "com.ainative.unity"
    if local_packages(unity).get(name) != FRAMEWORK / "packages" / name:
        raise ValueError(f"{name} must reference the same framework checkout as this tool.")
    with tempfile.TemporaryDirectory(prefix="game-framework-") as temporary:
        subprocess.run(["dotnet", "restore", str(project), "--locked-mode"], cwd=FRAMEWORK, check=True)
        subprocess.run(["dotnet", "publish", str(project), "--no-restore", "-c", "Release", "-o", temporary],
                       cwd=FRAMEWORK, check=True)
        files = [Path(temporary) / (name + ".dll") for name in ASSEMBLIES]
        for source in files:
            if not source.is_file():
                raise SystemExit(f"Missing published Unity dependency: {source.name}")
        plugins = unity / "Assets/Plugins/Framework"
        plugins.mkdir(parents=True, exist_ok=True)
        for source in files:
            destination = plugins / source.name
            if not destination.exists() or not filecmp.cmp(source, destination, shallow=False):
                shutil.copyfile(source, destination)
    print(f"Framework ready: {unity}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("unity_project", type=Path)
    try:
        prepare(parser.parse_args().unity_project.resolve())
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Could not prepare Unity: {error}\n")
