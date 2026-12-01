"""Local source packages for development and isolated verification checkouts."""
import json
from pathlib import Path, PureWindowsPath
import shutil
import os
import uuid


def verification_workspace(output):
    # Unity's managed shader importers still encounter MAX_PATH on Windows.
    # Keep the isolated project short, persistent and explicitly locatable.
    workspace = (Path(output.anchor) / "unity-verification" / uuid.uuid4().hex[:12]
                 if os.name == "nt" else output / "workspace")
    workspace.mkdir(parents=True, exist_ok=False)
    (output / "workspace.txt").write_text(str(workspace) + "\n", encoding="utf-8")
    return workspace


def local_packages(project):
    packages = project / "Packages"
    dependencies = json.loads((packages / "manifest.json").read_bytes())["dependencies"]
    result = {}
    for name, reference in dependencies.items():
        if not name.startswith("com.ainative."):
            continue
        relative = reference.removeprefix("file:")
        if relative == reference or not relative or Path(relative).is_absolute() or PureWindowsPath(relative).anchor:
            raise ValueError(f"Expected a relative file: reference for {name}: {reference}")
        if (packages / name).exists():
            raise ValueError(f"Embedded package shadows repository source: {packages / name}. "
                             "Move it outside Packages after preserving any local edits.")
        source = (packages / relative).resolve()
        if json.loads((source / "package.json").read_bytes())["name"] != name:
            raise ValueError(f"Package identity differs: {source}")
        result[name] = source
    return result


def copy_verification_project(project, workspace):
    # Preserve relative file: references without pointing a test Editor at the live source tree.
    sources = local_packages(project)
    target = workspace / "examples/unity" / project.name
    for directory in ("Assets", "Packages", "ProjectSettings"):
        shutil.copytree(project / directory, target / directory)
    manifest = target / "Packages/manifest.json"
    data = json.loads(manifest.read_bytes())
    changed = False
    for name, source in sources.items():
        shutil.copytree(source, workspace / "packages" / name)
        relative = os.path.relpath(workspace / "packages" / name, manifest.parent)
        reference = "file:" + Path(relative).as_posix()
        if reference != data["dependencies"][name]:
            data["dependencies"][name] = reference
            changed = True
    if changed:
        manifest.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    local_packages(target)
    return target
