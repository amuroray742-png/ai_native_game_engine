"""Local source packages for development and isolated verification checkouts."""
import json
from pathlib import Path, PureWindowsPath
import shutil
import os
import sys
import tempfile
import uuid


def _long_metal_path(workspace):
    # Unity 6000.3.23f1 的两个 Mesh Pass 会在 HLSL 诊断路径达到 260 字节时断开。
    # 按仓库最长的示例工程名和当前 URP 包缓存布局预留空间。
    include = (workspace.resolve() / "examples/unity/LocalizationDemo/Library/PackageCache" /
               "com.unity.render-pipelines.core@0bb36005e9ba/Editor/Lighting/ProbeVolume/VoxelizeScene.hlsl")
    return len(os.fsencode(include)) >= 260


def verification_workspace(output):
    # Unity 的托管着色器导入器在 Windows 上仍可能受 MAX_PATH 限制。
    # 隔离工程使用短路径，保留目录并显式记录位置。
    workspace = output / "workspace"
    if sys.platform == "darwin" and _long_metal_path(workspace):
        parent = Path(os.environ.get("AINATIVE_CI_WORKSPACE") or "/private/tmp").resolve(strict=True)
        if _long_metal_path(parent / "unity-XXXXXXXX"):
            raise ValueError(f"Choose a shorter AINATIVE_CI_WORKSPACE for Metal shader imports: {parent}")
        workspace = Path(tempfile.mkdtemp(prefix="unity-", dir=parent))
    elif sys.platform == "win32":
        parent = Path(output.anchor) / "unity-verification"
        if os.environ.get("AINATIVE_CI_WORKSPACE"):
            parent = Path(os.environ["AINATIVE_CI_WORKSPACE"]).resolve(strict=True)
        workspace = parent / uuid.uuid4().hex[:12]
        workspace.mkdir(parents=True, exist_ok=False)
    else:
        workspace.mkdir(parents=True, exist_ok=False)
    (output / "workspace.txt").write_text(str(workspace) + "\n", encoding="utf-8")
    return workspace


def local_packages(project, *, dependencies=None):
    packages = project / "Packages"
    if dependencies is None:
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
    # 保留相对 file: 引用，同时避免测试 Editor 指向正在开发的源码目录。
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
