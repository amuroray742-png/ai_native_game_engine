"""Shared checks for the three Unity deployment layouts. Read CLR metadata without loading game code."""
from contextlib import contextmanager
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

from game_files import atomic_write
from game_native import compatible_native, host_library

PROBE = Path(__file__).parent / "unity/PluginIdentity.cs"
NATIVE = {"win-x64": "ainative_jolt.dll", "linux-x64": "libainative_jolt.so", "osx-arm64": "libainative_jolt.dylib"}


def managed_layout(directory, names):
    return {name: directory / ("Editor" if name == "AiNative.Save.Tools" else "") / (name + ".dll")
            for name in names}


def _check_importer(path, rid, player=None):
    meta = path.with_name(path.name + ".meta")
    if not meta.exists():
        return
    text = meta.read_text(encoding="utf-8-sig")
    if "PluginImporter:" not in text:
        return  # 未定制时 Unity 使用目录导入约定。
    if re.search(r"(?m)^\s*isExplicitlyReferenced: 1\s*$", text):
        raise ValueError(f"Incompatible plugin references: {meta}")
    host = rid or host_library()[0]
    cpu = "ARM64" if host == "osx-arm64" else "x86_64"
    system = {"win-x64": "Windows", "osx-arm64": "OSX", "linux-x64": "Linux"}[host]
    target = player or {"Windows": "windows", "OSX": "macos", "Linux": "linux"}[system]
    platform = {"windows": "Win64", "linux": "Linux64", "macos": "OSXUniversal", "android": "Android"}[target]
    enabled = {}
    exclusions = set()
    for block in text.split("- first:")[1:]:
        header = block.strip().splitlines()[0]
        group, _, name = header.partition(":")
        key = name.strip() if group == "Standalone" else group
        enabled[key] = bool(re.search(r"enabled: 1\b", block))
        exclusions.update(re.findall(r"Exclude (\w+): 1\b", block))
        if key == "Editor" and enabled[key]:
            for field, expected in (("CPU", cpu), ("OS", system)):
                value = re.search(rf"\b{field}: (\S+)", block)
                if value and value[1] not in ("AnyCPU", "AnyOS", "Any", expected):
                    raise ValueError(f"Incompatible {field} in {meta}")
    if not enabled:
        return
    def active(key):
        if enabled.get("Any", False):
            return key not in exclusions
        return enabled.get(key, False)
    if not active("Editor"):
        raise ValueError(f"Plugin disabled in Editor: {meta}")
    if path.parent.name == "Editor":
        if enabled.get("Any") or any(value for key, value in enabled.items() if key != "Editor"):
            raise ValueError(f"Editor-only plugin enabled for Player: {meta}")
    elif not active(platform):
        raise ValueError(f"Plugin disabled for {platform}: {meta}")


def _identities(paths):
    if not paths:
        return {}
    result = subprocess.run(["dotnet", "run", "--file", str(PROBE)], input=json.dumps([str(p) for p in paths]),
                            text=True, capture_output=True, cwd=PROBE.parent)
    if result.returncode:
        raise ValueError(f"Cannot read assembly identities: {result.stderr} {result.stdout}")
    return json.loads(result.stdout.splitlines()[-1])


def _sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def manifest_path(project):
    parent = project.parent if project.name == "Unity" else project
    return parent / "artifacts/unity-plugins.json"


def scan(project, managed, native=None, *, complete=False, player=None):
    """Check all Assets paths, including user folders, before publication and against the installed bytes."""
    expected = {p.name.casefold(): p for p in managed.values()}
    bridge = native[0] if native else None
    if native:
        path, source, rid = native
        if path.name != NATIVE[rid]:
            raise ValueError(f"Incompatible native plugin: {path}")
        expected[path.name.casefold()] = path
    for destination in (*expected.values(), manifest_path(project)):
        if destination.resolve() != destination:
            raise ValueError(f"Invalid plugin location: {destination}")
    reserved = {n.casefold() for n in NATIVE.values()} | set(expected)
    locations = {name.casefold(): path for name, path in managed.items()}
    paths = []
    unknown = []
    for path in sorted((project / "Assets").rglob("*")):
        if path.suffix.casefold() not in (".dll", ".so", ".dylib"):
            continue
        name = path.name.casefold()
        if path.is_symlink() or path.resolve() != path or not path.is_file():
            raise ValueError(f"Invalid plugin location: {path}")
        if name in reserved and (name not in expected or path.as_posix() != expected[name].as_posix()):
            raise ValueError(f"Duplicate or misplaced Unity plugin: {path}")
        if name not in expected:
            unknown.append(path)
        else:
            _check_importer(path, rid if path == bridge else None, None if path == bridge else player)
        if name.endswith(".dll") and path != bridge:
            paths.append(path)

    retained = None
    if native and source is None:
        # Android 构建只保留已登记的桌面文件，不把它带入隔离副本，也无需原构建缓存。
        manifest = manifest_path(project)
        retained = json.loads(manifest.read_bytes()).get("native") if manifest.is_file() else None
        if (not retained or retained["rid"] != rid or retained["path"] != bridge.relative_to(project).as_posix()
                or not bridge.is_file() or _sha(bridge) != retained["binaryHash"]):
            raise ValueError(f"Unverified desktop plugin: {bridge}")
    elif native and not compatible_native(source, rid, bridge.name):
        raise ValueError(f"Incompatible native plugin: {bridge}")
    identities = _identities(paths)
    for path in paths:
        full = identities[str(path)]
        name = full.split(",", 1)[0] if full else ""
        if path in managed.values() and name + ".dll" != path.name:
            raise ValueError(f"Unexpected assembly identity {name}: {path}")
        if name.casefold() in locations and locations[name.casefold()] != path:
            raise ValueError(f"Duplicate assembly {name}: {path}")
        if name in ("Game.Rules", "Game.Hosting"):
            raise ValueError(f"Duplicate source assembly {name}: {path}")
    for path in unknown:
        print(f"Preserving unmanaged plugin: {path}", file=sys.stderr)
    if not complete:
        manifest = manifest_path(project)
        if manifest.exists():
            previous = json.loads(manifest.read_bytes())
            for info in previous["managed"].values():
                installed = project / info["path"]
                if installed in managed.values() and installed.is_file() and _sha(installed) != info["sha256"]:
                    raise ValueError(f"Modified installed assembly: {installed}")
            prior = previous.get("native")
            if prior and bridge and bridge.exists() and _sha(bridge) != prior["binaryHash"]:
                raise ValueError(f"Modified native bridge: {bridge}")
        return
    result = {"managed": {}, "unknown": [p.relative_to(project).as_posix() for p in unknown]}
    for name, path in managed.items():
        if not path.is_file():
            raise ValueError(f"Missing Unity dependency: {path}")
        result["managed"][name] = dict(path=path.relative_to(project).as_posix(),
                                       identity=identities[str(path)], sha256=_sha(path))
    if retained:
        result["native"] = retained
    elif native:
        info = json.loads((source / "native-build.json").read_bytes())
        if not bridge.is_file() or _sha(bridge) != info["binaryHash"]:
            raise ValueError(f"Native plugin digest mismatch: {bridge}")
        result["native"] = {key: info[key] for key in ("rid", "abi", "joltCommit", "joltcCommit", "binaryHash")}
        result["native"]["frameworkRevision"] = info.get("frameworkRevision")
        result["native"]["inputs"] = {k: v for k, v in info.items() if k.endswith("Hash") and k != "binaryHash"}
        result["native"]["path"] = bridge.relative_to(project).as_posix()
    return result


def stage_managed_plugin(changes, project, relative, source):
    """单独更新一个框架 DLL 时，在同一批写入中刷新已有清单。清单外的手动改动仍会被拒绝。"""
    manifest = manifest_path(project)
    if not manifest.is_file():
        return
    report = json.loads(manifest.read_bytes())
    entry = next((info for info in report["managed"].values() if info["path"] == relative), None)
    if entry is None:
        return
    installed, digest = project / relative, _sha(source)
    if installed.is_file() and _sha(installed) not in (entry["sha256"], digest):
        raise ValueError(f"Modified installed assembly: {installed}")
    if entry["sha256"] != digest:
        entry.update(identity=_identities([source])[str(source)], sha256=digest)
        changes.write(manifest, (json.dumps(report, indent=2, sort_keys=True) + "\n").encode())


@contextmanager
def publish_example(project, managed, native=None, *, player=None):
    scan(project, managed, native, player=player)
    files = [*managed.values(), manifest_path(project)]
    if native:
        files.append(native[0])
    before = {p: p.read_bytes() if p.exists() else None for p in files}
    try:
        yield
        record_plugins(project, managed, native, player=player)
    except BaseException:
        for path, data in before.items():
            if data is None:
                path.unlink(missing_ok=True)
            elif not path.exists() or path.read_bytes() != data:
                atomic_write(path, data)
        raise


def record_plugins(project, managed, native=None, *, player=None):
    report = scan(project, managed, native, complete=True, player=player)
    path = manifest_path(project)
    atomic_write(path, (json.dumps(report, indent=2, sort_keys=True) + "\n").encode())


def verify_game(root, layout, native, *, player=None):
    report = scan(root / "Unity", layout, native, complete=True, player=player)
    previous = json.loads((manifest_path(root / "Unity")).read_bytes())
    for name, info in report["managed"].items():
        if previous["managed"].get(name) != info:
            raise ValueError(f"Installed assembly differs from preparation: {info['path']}")
    if previous.get("native") != report.get("native") or set(previous["managed"]) != set(report["managed"]):
        raise ValueError("Plugin set or native bridge differs from preparation")
    return report
