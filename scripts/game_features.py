"""Prepare UnityCore for every game and install optional game dependencies."""
import hashlib
from game_template import adapt_entry, migrate_layers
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
    pending = changes.edits.get(changes.root / path)
    xml = pending[1] if pending else (changes.root / path).read_bytes()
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


def wire_physics_layers(changes, *, direct=False):
    """Rules 只引用物理接口，由 Hosting 注入 Jolt。direct 供已在 Rules 中直接创建世界的旧游戏升级使用。"""
    def content(path):
        entry = changes.edits.get(changes.root / path)
        if entry:
            return entry[1]
        return (changes.root / path).read_bytes() if (changes.root / path).is_file() else None

    if content("Hosting/Game.Hosting.csproj") is None:
        return  # 未分层的旧规则工程自带条件引用。
    both = ("AiNative.Physics", "AiNative.Physics.Jolt")
    for layer, dependencies in (("Rules", both if direct else both[:1]), ("Hosting", both)):
        path = f"{layer}/Game.{layer}.csproj"
        xml = content(path)
        existing = {re.split(r"[\\/]", item.get("Include", ""))[-1] for item in ET.fromstring(xml).iter("ProjectReference")}
        missing = [name for name in dependencies if name + ".csproj" not in existing]
        if missing:
            newline = "\r\n" if b"\r\n" in xml else "\n"
            lines = ["  <ItemGroup>", *(f'    <ProjectReference Include="../Framework/src/{name}/{name}.csproj" />'
                                       for name in missing), "  </ItemGroup>", ""]
            close = xml.rfind(b"</Project>")
            changes.write(path, xml[:close] + newline.join(lines).encode() + xml[close:])
        path = f"Unity/Assets/Game/{layer}/Game.{layer}.asmdef"
        if content(path) is None:
            continue
        settings = staged(changes, path)
        dlls = settings.setdefault("precompiledReferences", [])
        missing = [name + ".dll" for name in dependencies if name + ".dll" not in dlls]
        if settings.get("overrideReferences") and missing:
            dlls.extend(missing)
            changes.json(path, settings)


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
        wire_physics_layers(changes)


def assembly_guid(meta):
    return "GUID:" + re.search(r"^guid: (\w+)", meta.read_text(), re.MULTILINE)[1]


def update_play_assembly(changes, additions):
    root = changes.root
    asm = staged(changes, ASSEMBLY)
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
            name = assembly_guid(meta)
        names.append(name)
    for feature, folder, assembly in (("multiplayer", "Multiplayer", "Game.Rooms"), ("save", "PlayerSave", "Game.PlayerSave")):
        if feature in additions:
            if use_guids:
                relative = f"Unity/Assets/{folder}/{assembly}.asmdef.meta"
                meta = root / relative
                if not meta.is_file():
                    meta = root / "Framework/templates/features" / feature / relative
                assembly = assembly_guid(meta)
            names.append(assembly)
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

def migrate_room_probe(changes, templates):
    folder = "Unity/Assets/Multiplayer/"
    old = folder + "RoomUiSmoke.cs"
    source = templates / "features/multiplayer"
    if (changes.root / old).exists():
        data = (changes.root / old).read_bytes().replace(b"\r\n", b"\n")
        if hashlib.sha256(data).hexdigest() != "746716834a3b2892c9bfc465dc3318620aa6afde914380916aead52fd75c1e62":
            raise ValueError(f"Custom {old}. Move the acceptance probe before updating.")
        changes.remove(old)
    for path in [source / folder / "Acceptance.meta", *sorted((source / folder / "Acceptance").iterdir())]:
        relative = path.relative_to(source)
        if path.name == "RoomUiSmoke.cs.meta" and (changes.root / (old + ".meta")).exists():
            changes.write(relative, (changes.root / (old + ".meta")).read_bytes(), new=True)
            changes.remove(old + ".meta")
        else:
            changes.write(relative, path.read_bytes(), new=True)


OLD_SCORE_RECIPES = (
    "6490c6d371480f53bf20e14901103c6fc6342cb6860b6c86d8f85a55fe2b5179",
    "1ad7aaea7f68b49bfe91d508a7ce75b48583518767c0f850e83e52ab1df23910",
)


def migrate_save_scripts(changes, *, current_entry):
    """Keep the menu, navigation and score recipe at the same save API version."""
    root = changes.root
    base = root / "Framework/templates/features/save"
    folder = "Unity/Assets/PlayerSave/"
    menu = folder + "PlayerSaveMenu.cs"
    if not (root / menu).is_file():
        return

    prior = hashlib.sha256((root / menu).read_bytes().replace(b"\r\n", b"\n")).hexdigest()
    if current_entry:
        # An installed, already decoupled menu can be game-owned.
        if prior != "adb00459dce2eaea15a9c3515b3cf31ff3e62e7d77f9edfaa7aa97d07e0350aa":
            recipe = root / folder / "Editor/ScoreRecipe.cs"
            if recipe.is_file() and hashlib.sha256(recipe.read_bytes().replace(b"\r\n", b"\n")).hexdigest() in OLD_SCORE_RECIPES:
                raise ValueError(f"Custom {menu} with an obsolete ScoreRecipe. Migrate the save scripts together.")
            return
    elif prior not in ("854035c739508d281f8fdcb4a770cb86486a46c3d8cea0fbff729b9671228b9a",
                        "873062538ef30b645637858d0aac0b1e73578d89ebd81d56c84626e3318ef415",
                        "b0784e5186e57ba6bd61438fb3945a9df793fc5b8566e23767dc5f0da7e371be"):
        raise ValueError(f"Custom {menu}. Migrate the game entry before updating.")

    changes.write(menu, (base / menu).read_bytes())
    migrate_save_companions(changes, base, folder)


def migrate_save_companions(changes, base, folder):
    root = changes.root
    for script, known in (
        ("PlayerSaveNavigation.cs", ("7fb0f1fe7b2ad666ccfc78067900fd395eba048ccf3f06346cef3391a91e3212",)),
        ("ScoreProgress.cs", ("e58a2b5a41343843505344d947cff7c57910cea38ac2503e0344bc7a93b126c7",
                              "99792674f54502eab8867c6d09189a89bfaf3d6d7c965f49231c6e76abb45316")),
        ("Editor/ScoreRecipe.cs", OLD_SCORE_RECIPES + (
            "02a71c6695d7dece46dd40033a1e21fd6201c078212bf2c5f79557034bbdad75",)),
        ("Editor/RegisterScoreTools.cs", ("ccce6c06749c628e1d8938016bbe9c088a9eae0e4319b48cc1e8713a2c69fb28",)),
    ):
        path = folder + script
        source = (base / path).read_bytes()
        if script == "PlayerSaveNavigation.cs" and not (root / path).exists():
            changes.write(path, source, new=True)
            changes.write(path + ".meta", (base / (path + ".meta")).read_bytes(), new=True)
            continue
        current = (root / path).read_bytes().replace(b"\r\n", b"\n") if (root / path).is_file() else None
        if current == source.replace(b"\r\n", b"\n"):
            continue
        if current is None or hashlib.sha256(current).hexdigest() not in known:
            raise ValueError(f"Custom or missing {path}. Review save scripts before upgrading.")
        changes.write(path, source)


def stage_entry(changes):
    """Upgrade the known room bootstrap only on explicit upgrade or feature install."""
    root = changes.root
    templates = root / "Framework/templates"
    entry = "Unity/Assets/Game/GameApplication.cs"
    source = templates / "singleplayer" / entry
    if not source.is_file():
        return

    migrate_layers(changes)

    def digest(path):
        return hashlib.sha256((root / path).read_bytes().replace(b"\r\n", b"\n")).hexdigest()

    if (root / entry).exists():
        if (root / entry).read_bytes().replace(b"\r\n", b"\n") == source.read_bytes().replace(b"\r\n", b"\n"):
            migrate_save_scripts(changes, current_entry=True)
            return
        if digest(entry) != "b9f4e246c0ab95f65e60476485d2095005d2d5af6c3bd0f4d2f3808bab753f63":
            raise ValueError(f"Custom {entry}. Compare with Framework/templates/singleplayer/{entry} before migrating.")
        changes.write(entry, source.read_bytes())
    else:
        for suffix in ("", ".meta"):
            changes.write(entry + suffix, (templates / "singleplayer" / (entry + suffix)).read_bytes(), new=True)

    # 旧视图依赖 Opening 事件。只有已知的模板可自动改为显式启动。
    screens = {
        "ScoreScreen": ("9ba09744897a9ce2b2fa8035e2d601ff6ee421e0309a3f7c80ba107ace0b0015",
                        "0c1de83fd29a3117205d3b411dab8128ef3429cb6cbf0a916b2a021034dd1af7"),
        "ChallengeScreen": ("54f90a14f83d5ec86e5ebdd29216d3791c7008bc79625dbc1b69ae9e52c12e39",
                            "7a5afce8b7fbff6489ffe010ebd611079d5e86a384ac194a20f0b9398b75c850"),
    }
    for name, known in screens.items():
        path = f"Unity/Assets/Game/{name}.cs"
        if not (root / path).is_file():
            continue
        current = templates / ("challenge/ChallengeScreen.cs" if name == "ChallengeScreen" else "singleplayer/" + path)
        if digest(path) in known:
            changes.write(path, current.read_bytes())
        elif b"GameApplication.Open(" not in (root / path).read_bytes():
            raise ValueError(f"Custom {path}. Bind the scene to GameApplication.Open before migrating.")
    test = "Unity/Assets/Tests/ScorePlayTests.cs"
    if (root / test).is_file() and digest(test) == "072c39b7070823a220abf453a4e20aa4c38584d7cc5971f8ffe84f6da251b1ba":
        changes.write(test, (templates / "singleplayer" / test).read_bytes())

    # 反转可选程序集引用，连同入口在同一个 Changes 中发布。
    features = set()
    for feature, folder, script, assembly, suffix in (
        ("multiplayer", "Multiplayer", "RoomApplication", "Game.Rooms", "Rooms"),
        ("save", "PlayerSave", "PlayerSaveMenu", "Game.PlayerSave", "Save"),
    ):
        path = f"Unity/Assets/{folder}/{script}.cs"
        if not (root / path).exists():
            continue
        base = templates / "features" / feature
        if feature == "save":
            migrate_save_scripts(changes, current_entry=False)
        else:
            if digest(path) not in ("d314b2e56b73b2bbfa2633a9a572d7a47172ff283bcc334fd00bdfa6f659986a",
                                    "265622e029d24a975c6b8142ba74be474ac4177419c6a5046036f0034489e5a3"):
                raise ValueError(f"Custom {path}. Migrate the game entry before updating.")
            changes.write(path, (base / path).read_bytes())
        for ext in (".cs", ".cs.meta"):
            target = "Unity/Assets/Game/GameApplication." + suffix + ext
            changes.write(target, (base / target).read_bytes(), new=True)
        asm = f"Unity/Assets/{folder}/{assembly}.asmdef"
        settings = read_json(root, asm)
        remove = {"Game.Play"}
        play_meta = root / (ASSEMBLY + ".meta")
        if play_meta.exists():
            remove.add(assembly_guid(play_meta))
        if feature == "multiplayer":
            remove.add("AiNative.Unity.Multiplayer.Acceptance")
            remove.add(assembly_guid(root / "Framework/packages/com.ainative.unity.multiplayer/Acceptance/AiNative.Unity.Multiplayer.Acceptance.asmdef.meta"))
            migrate_room_probe(changes, templates)
        settings["references"] = [ref for ref in settings["references"] if ref not in remove]
        changes.json(asm, settings)
        features.add(feature)
    if features:
        update_play_assembly(changes, features)
