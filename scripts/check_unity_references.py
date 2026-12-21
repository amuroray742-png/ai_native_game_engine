"""Resolve local Unity declarations per project, before checking the Player boundary."""
from graphlib import CycleError, TopologicalSorter
import json
from pathlib import Path
import re


# External assemblies installed by Unity, UPM or the optional audio SDK.
EXTERNAL = {
    "FMODUnity", "UniTask", "Unity.InputSystem", "Unity.InputSystem.TestFramework",
    "Unity.RenderPipelines.Core.Runtime", "Unity.RenderPipelines.Universal.Runtime",
    "Unity.ScriptableBuildPipeline", "Unity.ScriptableBuildPipeline.Editor",
    "Unity.TextMeshPro", "Unity.ugui", "UnityEngine.UI",
}
EXTERNAL_GUIDS = {"f51ebe6a0ceec4240a699833d6309b23": "UniTask"}
FRIENDS = {
    "AiNative.UnityCore": {"AiNative.UnityCore.EditTests", "AiNative.UnityCore.PlayTests", "AiNative.UnityCore.TestSupport"},
    "AiNative.UnityCore.Assets": {"AiNative.UnityCore.Assets.Editor", "AiNative.UnityCore.Assets.EditTests",
                                  "AiNative.UnityCore.Assets.PlayTests", "AiNative.UnityCore.UI.PlayTests", "UIDemo.Acceptance"},
    "AiNative.UnityCore.Assets.Editor": {"AiNative.UnityCore.Assets.EditTests"},
    "AiNative.UnityCore.UI": {"AiNative.UnityCore.UI.EditTests", "AiNative.UnityCore.UI.PlayTests"},
    "AiNative.Unity.Multiplayer": {"AiNative.Unity.Multiplayer.EditTests"},
    "GridGame.Play": {"GridGame.PlayTests", "GridGame.CycleTests"},
    "PhysicsSandbox.Play": {"PhysicsSandbox.PlayTests", "PhysicsSandbox.CycleTests", "PhysicsSandbox.Player.Editor"},
    "UIDemo": {"UIDemo.Acceptance"},
}
ACCEPTANCE = {"AINATIVE_ACCEPTANCE", "ROOM_UI_SMOKE", "UNITY_EDITOR"}


def friends(path):
    text = path.read_text(encoding="utf-8-sig")
    yield from re.findall(r'\bInternalsVisibleTo(?:Attribute)?\s*\(\s*@?"([^"]+)"', text)


def cycles(graph, kind):
    try:
        TopologicalSorter(graph).prepare()
    except CycleError as error:
        path = (p.name if isinstance(p, Path) else p for p in reversed(error.args[1]))
        yield kind + " cycle: " + " -> ".join(path)


def assembly_guid(path):
    meta = path.with_suffix(".asmdef.meta")
    if meta.is_file():
        match = re.search(r"^guid:\s*([0-9a-fA-F]{32})\s*$", meta.read_text(), re.MULTILINE)
        if match:
            return match[1].lower()
    return None


def resolve(ref, guids):
    if ref.startswith("GUID:"):
        return guids.get(ref[5:].lower(), ref)
    return ref


def boundary(asm):
    if "TestAssemblies" in asm.get("optionalUnityReferences", []):
        return "test"
    if asm.get("includePlatforms") == ["Editor"]:
        return "editor"
    for condition in asm.get("defineConstraints", []):
        if {v.strip() for v in condition.split("||")} <= ACCEPTANCE:
            return "acceptance"
    return "player"


def check_visibility(path, asm, refs, assemblies, runtime):
    name = asm["name"]
    kind = boundary(asm)
    required = name in {"GridGame.Play", "PhysicsSandbox.Play", "AssetsDemo", "UIDemo", "AiNative.NetworkDemo",
                        "Game.Play", "Game.Rules", "Game.Hosting", "Game.PlayerSave", "Game.Rooms"} or runtime
    if required and kind != "player":
        yield f"{path}: {name} must be a Player assembly"
    if required:
        optional = name in {"AiNative.UnityCore.Input", "AiNative.UnityCore.Localization"}
        if (asm.get("includePlatforms") or asm.get("excludePlatforms") or
                asm.get("defineConstraints", []) != (["AINATIVE_HAS_UNITYCORE"] if optional else [])):
            yield f"{path}: unexpected platform or define restriction for Player assembly {name}"
    if name.endswith(".Editor") and kind not in ("editor", "test"):
        yield f"{path}: {name} requires Editor-only platforms"
    if name.endswith(("Tests", ".TestSupport")) and kind != "test":
        yield f"{path}: {name} requires TestAssemblies"
    if name.endswith(".Acceptance") and kind != "acceptance":
        yield f"{path}: {name} requires an acceptance-only define"
    if kind != "player":
        return
    for ref in refs:
        if ref in assemblies:
            target = boundary(assemblies[ref])
        elif ref.endswith(".Editor") or ref == "Unity.InputSystem.TestFramework":
            target = "editor"
        else:
            continue
        # These two games compile their smoke code only under UNITY_EDITOR or AINATIVE_ACCEPTANCE.
        if (ref == "AiNative.Unity.Multiplayer.Acceptance" and target == "acceptance"
                and name in {"GridGame.Play", "PhysicsSandbox.Play"}):
            continue
        if target != "player":
            yield f"{path}: Player {name} cannot reference {target} assembly {ref}"
    for dll in asm.get("precompiledReferences", []):
        if forbidden_player_dll(dll):
            yield f"{path}: Player {name} cannot import {dll}"


def forbidden_player_dll(dll):
    return (dll in {"nunit.framework.dll", "SaveEditorProbe.dll", "Unity.InputSystem.TestFramework.dll",
                    "UnityEditor.dll", "UnityEngine.TestRunner.dll"} or dll.startswith("UnityEditor.")
            or dll.endswith((".Editor.dll", ".Tools.dll", "Tests.dll", ".TestSupport.dll", ".Acceptance.dll")))


def check_runtime(path, asm, refs, policy):
    name = asm["name"]
    allowed = policy.get(name.removeprefix("AiNative."))
    if allowed is None or not name.startswith("AiNative."):
        yield f"{path}: specify runtime dependencies for {name} in RUNTIME"
        return
    dlls = asm.get("precompiledReferences", [])
    for values, binary in ((refs, False), (dlls, True)):
        for ref in values:
            if ref not in allowed or ref.endswith(".dll") != binary:
                yield f"{path}: unexpected runtime reference {ref}"
    for ref in allowed:
        if ref not in (dlls if ref.endswith(".dll") else refs):
            yield f"{path}: missing {ref}"
    if (any(ref.endswith(".dll") for ref in allowed) or name == "AiNative.UnityCore") and asm.get("overrideReferences") is not True:
        yield f"{path}: require overrideReferences"


def check_installation(path, asm, refs, owners, installed):
    owner = owners[asm["name"]]
    if owner not in installed:
        return
    optional = {item["name"] for item in asm.get("versionDefines", [])
                if item["define"] in asm.get("defineConstraints", [])}
    for ref in refs:
        dependency = owners.get(ref)
        if dependency and dependency != owner and dependency not in installed[owner] and dependency not in optional:
            yield f"{path}: missing package dependency {dependency} for {ref}"


def check_assemblies(paths, policy, packages, installed, visible, features):
    assemblies, owners, guids = {}, {}, dict(EXTERNAL_GUIDS)
    for path, asm in paths.items():
        name = asm["name"]
        if name in assemblies:
            yield f"{path}: duplicate assembly {name}"
        assemblies[name] = asm
        guid = assembly_guid(path)
        if guid:
            if guid in guids:
                yield f"{path}: duplicate assembly GUID {guid}"
            guids[guid] = name
        if path.is_relative_to(packages):
            owners[name] = path.relative_to(packages).parts[0]

    graph = {}
    for path, asm in paths.items():
        name = asm["name"]
        raw = asm.get("references", [])
        if len({ref.startswith("GUID:") for ref in raw}) > 1:
            yield f"{path}: mixed GUID and name references"
        refs = [resolve(r, guids) for r in raw]
        # game_features.update_play_assembly adds these edges during installation,
        # including when the committed template uses GUID references.
        if name == "Game.Play":
            refs.extend(features)
        graph[name] = refs
        runtime = path.is_relative_to(packages) and "Runtime" in path.relative_to(packages).parts
        if runtime:
            yield from check_runtime(path, asm, refs, policy)
            yield from check_installation(path, asm, refs, owners, installed)
        else:
            for ref in refs:
                if (not path.is_relative_to(packages) and ref == "Unity.InputSystem"
                        and "com.unity.inputsystem" not in visible):
                    yield f"{path}: {ref} requires installing com.unity.inputsystem"
                if not path.is_relative_to(packages) and ref in owners and owners[ref] not in visible:
                    yield f"{path}: {ref} requires installing {owners[ref]}"
                if ref not in assemblies and ref not in EXTERNAL:
                    yield f"{path}: unknown assembly {ref}"
        yield from check_visibility(path, asm, refs, assemblies, runtime)
    yield from cycles(graph, "assembly")


def check_unity(root, policy):
    packages = root / "packages"
    installed = {}
    for path in packages.glob("com.ainative.*/package.json"):
        manifest = json.loads(path.read_bytes())
        if manifest["name"] != path.parent.name:
            yield f"{path}: package name does not match directory"
        installed[path.parent.name] = set(manifest.get("dependencies", {}))
    yield from cycles(installed, "package")

    def read(folder):
        return {p: json.loads(p.read_bytes()) for p in sorted(folder.rglob("*.asmdef"))}

    shared = read(packages)
    def closure(manifest, additions=()):
        if not manifest.exists():
            return set(installed)
        pending = list(json.loads(manifest.read_bytes())["dependencies"]) + list(additions)
        visible = set()
        while pending:
            package = pending.pop()
            if package not in visible:
                visible.add(package)
                pending.extend(installed.get(package, ()))
        return visible

    groups = []
    game_folders = sorted((root / "examples/unity").glob("*/Assets"))
    for assets in game_folders:
        groups.append((read(assets), closure(assets.parent / "Packages/manifest.json"), ()))

    templates = root / "templates"
    starter = templates / "singleplayer/Unity"
    base = read(starter / "Assets")
    # Match the independent save and multiplayer additions in game_features.merge_unity_packages.
    for save in (False, True):
        for rooms in (False, True):
            paths = base.copy()
            additions = []
            features = []
            if save:
                paths.update(read(templates / "features/save/Unity/Assets"))
                additions.append("com.ainative.unitycore.save")
                features.append("Game.PlayerSave")
            if rooms:
                paths.update(read(templates / "features/multiplayer/Unity/Assets"))
                features.append("Game.Rooms")
                additions.extend(("com.ainative.unitycore.ui", "com.ainative.unity.multiplayer"))
            groups.append((paths, closure(starter / "Packages/manifest.json", additions), features))

    # An asmdef owns sources up to the next nested definition.
    folders = {p.parent: a["name"] for group in [shared, *(paths for paths, _, _ in groups)] for p, a in group.items()}
    for folder in [packages, templates, *game_folders]:
        for source in folder.rglob("*.cs"):
            for friend in friends(source):
                owner = next((folders[p] for p in source.parents if p in folders), None)
                if friend not in FRIENDS.get(owner, ()):
                    yield f"{source}: unexpected friend {friend} from {owner}"
    # Shared declarations belong to each project. Emit a given package error only once.
    seen = set()
    for group, visible, features in groups:
        for error in check_assemblies(shared | group, policy, packages, installed, visible, features):
            if error not in seen:
                seen.add(error)
                yield error
