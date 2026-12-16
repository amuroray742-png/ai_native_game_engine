"""Prepare UnityCore for every game and install optional game dependencies."""
import hashlib
from game_template import adapt_entry
import json
import re
import subprocess
import xml.etree.ElementTree as ET

FEATURES = ("multiplayer", "physics", "localization", "save")
CORE = "com.ainative.unitycore"
NETWORK = CORE + ".network"
INPUT = CORE + ".input"
INPUT_UI = INPUT + ".ui"
UNITASK = "com.cysharp.unitask"
REGISTRY = "https://package.openupm.com"
MANIFEST = "Unity/Packages/manifest.json"
PACKAGE_LOCK = "Unity/Packages/packages-lock.json"
ASSEMBLY = "Unity/Assets/Game/Game.Play.asmdef"


def read_json(root, path):
    try:
        return json.loads((root / path).read_bytes())
    except ValueError as error:
        raise ValueError(f"Invalid JSON in {path}: {error}") from error


def staged(changes, name):
    entry = changes.edits.get(changes.root / name)
    return json.loads(entry[1]) if entry else read_json(changes.root, name)


def migrate_input_packages(root, manifest, locked):
    dependencies = manifest["dependencies"]
    testables = manifest.get("testables", [])
    for old, new in (("com.ainative.unity.input", INPUT), ("com.ainative.unity.input.ui", INPUT_UI)):
        if old not in dependencies:
            continue
        # 只替换指向旧框架目录的本地引用，保留游戏自定义包的来源。
        path = f"file:../../Framework/packages/{old}"
        if (dependencies[old] != path or (root / "Unity/Packages" / old).exists() or
                locked.get(old, {}).get("version", path) != path):
            raise ValueError(f"Custom {old} reference. Migrate it to {new} manually. See docs/input.md.")
        del dependencies[old]
        locked.pop(old, None)
        dependencies.setdefault(new, f"file:../../Framework/packages/{new}")
        if old in testables:
            testables.remove(old)
            if new not in testables:
                testables.append(new)


def merge_unity_packages(changes, *, multiplayer, save=False):
    root = changes.root
    packages = root / "Framework/packages"
    manifest = read_json(root, MANIFEST)
    dependencies = manifest["dependencies"]
    registries = manifest.setdefault("scopedRegistries", [])
    if (root / "Unity/Packages" / UNITASK).exists():
        raise ValueError(f"{MANIFEST}: an embedded Unity/Packages/{UNITASK} shadows the required registry package")
    routes = [(len(scope), registry["url"].rstrip("/")) for registry in registries for scope in registry["scopes"]
              if UNITASK == scope or UNITASK.startswith(scope + ".")]
    if routes:
        longest = max(length for length, url in routes)
        for length, url in routes:
            if length == longest and url != REGISTRY:
                raise ValueError(f"{MANIFEST}: {UNITASK} already uses {url}")
    registry = next((r for r in registries if r["url"].rstrip("/") == REGISTRY), None)
    if registry is None:
        registries.append({"name": "OpenUPM", "url": REGISTRY, "scopes": [UNITASK]})
    elif UNITASK not in registry["scopes"]:
        registry["scopes"].append(UNITASK)

    lock_path = root / PACKAGE_LOCK
    lock = read_json(root, PACKAGE_LOCK) if lock_path.exists() else {"dependencies": {}}
    locked = lock["dependencies"]
    required = {}
    local = [CORE]
    if save:
        local.append(CORE + ".save")
    migrate_input_packages(root, manifest, locked)
    # 早期的生命周期包与合并包同名，保留路径并按新的 package.json 刷新锁文件。
    if INPUT in dependencies or INPUT_UI in dependencies:
        local.append(INPUT)
    if INPUT_UI in dependencies:
        local.append(INPUT_UI)
    # 本地化输入提示也在锁文件中记录 UI 包名。只刷新框架自带的适配包。
    prompts = "com.ainative.unity.localization.input"
    if dependencies.get(prompts) == f"file:../../Framework/packages/{prompts}":
        local.append(prompts)
    if multiplayer:
        local.extend((NETWORK, CORE + ".assets", CORE + ".ui", "com.ainative.unity.multiplayer"))
    for name in local:
        path = f"file:../../Framework/packages/{name}"
        current = dependencies.get(name, path)
        if (not isinstance(current, str) or not current.startswith("file:") or
                (root / "Unity/Packages" / current[5:]).resolve() != packages / name or
                (root / "Unity/Packages" / name).exists()):
            raise ValueError(f"{MANIFEST}: {name} must resolve to {packages / name}")
        deps = read_json(packages / name, "package.json")["dependencies"]
        dependencies[name] = current
        required[name] = dict(version=current, depth=0, source="local", dependencies=deps)
    external = [(UNITASK, "registry", required[CORE]["dependencies"])]
    if multiplayer:
        # 集中记录联机包，使恢复被移除的条目后能重现已提交的清单。
        for name in local:
            dependencies[name] = dependencies.pop(name)
        assets = required[CORE + ".assets"]["dependencies"]
        network = required[NETWORK]["dependencies"]
        external.extend([("com.unity.modules.unitywebrequest", "builtin", network),
                         ("com.unity.modules.assetbundle", "builtin", assets),
                         ("com.unity.scriptablebuildpipeline", "registry", assets)])
    for name, source, deps in external:
        version = deps[name]
        if name in dependencies and dependencies[name] != version:
            raise ValueError(f"{MANIFEST}: {name} requires {version}, found {dependencies[name]}")
        required[name] = dict(version=version, depth=0 if name in dependencies else 1,
                              source=source, dependencies={})
    required[UNITASK]["url"] = REGISTRY
    if multiplayer:
        pipeline = required["com.unity.scriptablebuildpipeline"]
        pipeline.update(url="https://packages.unity.com",
                        dependencies={"com.unity.test-framework": "1.4.5", "com.unity.modules.assetbundle": "1.0.0"})
    for name, entry in required.items():
        previous = locked.get(name, {})
        for key in ("version", "source", "url"):
            if key in previous and previous[key] != entry.get(key):
                raise ValueError(f"{PACKAGE_LOCK}: incompatible {name}.{key} = {previous[key]}")
        locked[name] = {**previous, **entry}
    if manifest != read_json(root, MANIFEST):
        changes.json(MANIFEST, manifest)
    # 已有游戏可直接让 UPM 按清单解析完整依赖图。
    if lock_path.exists() and lock != read_json(root, PACKAGE_LOCK):
        changes.json(PACKAGE_LOCK, lock)


def upgrade_physics_runner(changes):
    # 仅接管完全匹配旧模板的文件。用户自定义加载器仍由游戏维护。
    previous = {
        "AiNative.Physics.targets": "8a1142891b19b42de6b649d49b726ee5dcb366e4903646def6fd742f7a515374",
        "GamePhysicsLoader.cs": "853fed9b116b0565c22c535ca74542cd9c2ae6da9f36b7e14b4cf9b2ee116362",
    }
    for name, digest in previous.items():
        path = "Runner/" + name
        source = changes.root / "Framework/templates/features/physics" / path
        if not (changes.root / path).is_file():
            print(f"Missing {path}. For Apple Silicon compare your integration with {source}.")
            continue
        current = (changes.root / path).read_bytes().replace(b"\r\n", b"\n")
        if hashlib.sha256(current).hexdigest() == digest:
            changes.write(path, source.read_bytes())
        elif current != source.read_bytes().replace(b"\r\n", b"\n"):
            print(f"Preserving customized {path}. For Apple Silicon compare with {source}.")


def install_physics_runner(changes):
    path = "Runner/Runner.csproj"
    xml = (changes.root / path).read_bytes()
    tree = ET.fromstring(xml)
    name = "AiNative.Physics.targets"
    for item in tree.iter("Import"):
        if item.get("Project", "").replace("\\", "/").split("/")[-1] == name:
            raise ValueError(f"{path}: already imports {name}")
    close = xml.rfind(b"</Project>")
    if tree.tag != "Project" or close < 0:
        raise ValueError(f"{path}: expected an SDK Project with a closing </Project> tag")
    newline = b"\r\n" if b"\r\n" in xml else b"\n"
    changes.write(path, xml[:close] + b'  <Import Project="AiNative.Physics.targets" />' + newline + xml[close:])


def install_features(changes, features):
    root = changes.root
    server = root / "Server"
    if "multiplayer" in features and server.exists() and (not server.is_dir() or any(server.iterdir())):
        raise ValueError(f"Server directory already exists and is not empty: {server}")
    preset = read_json(root, "game.json").get("template", "basic") if (root / "game.json").exists() else "basic"
    for feature in sorted(features):
        template = root / "Framework/templates/features" / feature
        tracked = subprocess.check_output(["git", "-C", str(template), "ls-files", "-z", "--", "."])
        for name in tracked.decode().split("\0"):
            if name:
                path = template / name
                content = adapt_entry(path) if preset != "basic" and name == "Server/Program.cs" else path.read_bytes()
                changes.write(name, content, new=True)
    if "physics" in features:
        install_physics_runner(changes)
    if "multiplayer" in features:
        # 旧游戏在 Runner 中直接编译这些源文件。
        # 生成的服务器可以引用同一份文件，避免重写用户工程。
        project = "Rules/Game.Rules.csproj"
        if not (root / project).exists():
            changes.write(project, (root / "Framework/templates/singleplayer" / project).read_bytes(), new=True)


def update_play_assembly(changes, additions):
    root = changes.root
    asm = read_json(root, ASSEMBLY)
    refs = asm.setdefault("references", [])
    if "AiNative.Unity.Input.UI" in refs:
        refs.remove("AiNative.Unity.Input.UI")
        if "AiNative.UnityCore.Input.UI" not in refs:
            refs.append("AiNative.UnityCore.Input.UI")
    assemblies = {"AiNative.UnityCore": CORE}
    if "multiplayer" in additions:
        assemblies["AiNative.UnityCore.Network"] = NETWORK
    use_guids = any(ref.startswith("GUID:") for ref in refs)
    names = []
    for name, package in assemblies.items():
        if use_guids:
            meta = root / "Framework/packages" / package / "Runtime" / (name + ".asmdef.meta")
            name = "GUID:" + re.search(r"^guid: (\w+)", meta.read_text(), re.MULTILINE)[1]
        names.append(name)
    if "multiplayer" in additions or (root / "Unity/Assets/Game/GameApplication.cs").exists() or "save" in additions:
        # UniTask 的运行时 .asmdef GUID 由包版本锁定。
        names.append("GUID:f51ebe6a0ceec4240a699833d6309b23" if use_guids else "UniTask")
    refs.extend(name for name in names if name not in refs)
    if asm.get("overrideReferences") and additions:
        dlls = asm.setdefault("precompiledReferences", [])
        if "physics" in additions:
            dlls.extend(n for n in ("AiNative.Physics.dll", "AiNative.Physics.Jolt.dll") if n not in dlls)
        if "multiplayer" in additions:
            dlls.extend(n for n in ("AiNative.Multiplayer.Protocol.dll", "Google.Protobuf.dll") if n not in dlls)
    if asm != read_json(root, ASSEMBLY):
        changes.json(ASSEMBLY, asm)

def stage_entry(changes):
    """Upgrade the known room bootstrap only on explicit upgrade or feature install."""
    root = changes.root
    templates = root / "Framework/templates"
    challenge = "Unity/Assets/Game/ChallengeScreen.cs"
    if (root / challenge).is_file():
        data = (root / challenge).read_bytes().replace(b"\r\n", b"\n")
        expected = (templates / "challenge/ChallengeScreen.cs").read_bytes()
        if hashlib.sha256(data).hexdigest() == "54f90a14f83d5ec86e5ebdd29216d3791c7008bc79625dbc1b69ae9e52c12e39":
            changes.write(challenge, expected)
        elif data != expected.replace(b"\r\n", b"\n") and b"ConfigureLocal(" not in data:
            raise ValueError("Custom ChallengeScreen must configure local games in ConfigureLocal before upgrade.")
    entry = "Unity/Assets/Game/GameApplication.cs"
    room = "Unity/Assets/Multiplayer/RoomApplication.cs"
    if not (templates / "singleplayer" / entry).is_file():
        return
    if (root / entry).exists():
        if (root / entry).read_bytes().replace(b"\r\n", b"\n") != (templates / "singleplayer" / entry).read_bytes().replace(b"\r\n", b"\n"):
            raise ValueError(f"Custom {entry}. Compare with Framework/templates/singleplayer/{entry} before migrating.")
        return
    if not (root / entry).exists():
        # 只升级仍与初版模板一致的文件，保留游戏已编写的 UI 与测试。
        originals = {
            "Unity/Assets/Game/ScoreScreen.cs": "9ba09744897a9ce2b2fa8035e2d601ff6ee421e0309a3f7c80ba107ace0b0015",
            "Unity/Assets/Tests/ScorePlayTests.cs": "072c39b7070823a220abf453a4e20aa4c38584d7cc5971f8ffe84f6da251b1ba",
        }
        for path, original_hash in originals.items():
            if (root / path).is_file():
                original = (root / path).read_bytes().replace(b"\r\n", b"\n")
                if hashlib.sha256(original).hexdigest() == original_hash:
                    changes.write(path, (root / "Framework/templates/singleplayer" / path).read_bytes())
        screen = root / "Unity/Assets/Game/ScoreScreen.cs"
        if screen.exists() and screen not in changes.edits and b"PlaySceneHost" in screen.read_bytes():
            raise ValueError(f"Custom {screen}. Migrate to GameSessionView to keep your changes.")
    if (root / room).exists():
        data = (root / room).read_bytes().replace(b"\r\n", b"\n")
        if hashlib.sha256(data).hexdigest() != "d314b2e56b73b2bbfa2633a9a572d7a47172ff283bcc334fd00bdfa6f659986a":
            raise ValueError(f"Custom {room}. Preserve the menu and migrate Core startup before adding GameApplication.")
        changes.write(room, (templates / "features/multiplayer" / room).read_bytes())
        asm = "Unity/Assets/Multiplayer/Game.Rooms.asmdef"
        settings = read_json(root, asm)
        if "Game.Play" not in settings["references"]:
            settings["references"].append("Game.Play")
            changes.json(asm, settings)
    for suffix in ("", ".meta"):
        changes.write(entry + suffix, (templates / "singleplayer" / (entry + suffix)).read_bytes(), new=True)
