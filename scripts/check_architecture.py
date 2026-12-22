"""Check declared project and Unity runtime references without launching an Editor."""
import json
from check_unity_references import assembly_guid, check_unity, cycles, friends, resolve
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
# Each entry lists only direct references. Changes to a public boundary need an explicit review.
PROJECTS = {
    "Core": (),
    "Fsm": (),
    "Input": (),
    "Input.Tool": ("Input", "Config.Tool"),
    "Config": (),
    "Save": (),
    "Save.Tools": ("Save",),
    "Save.Storage": ("Save",),
    "Config.Tool": ("Config", "Localization"),
    "Localization": (),
    "Physics": (),
    "Physics.Jolt": ("Physics",),
    "Hosting": ("Core",),
    "Headless": ("Hosting",),
    "Multiplayer.Protocol": (),
    "Server.Protocol": ("Multiplayer.Protocol",),
    "Server": ("Server.Protocol", "Multiplayer.Protocol"),
    "Server.Host": ("Server",),
    "Server.Rooms": ("Server", "Hosting"),
    "GridGame": ("Core",),
    "PhysicsSandbox": ("Core", "Physics"),
    "GridGame.Hosting": ("GridGame", "Hosting"),
    "PhysicsSandbox.Hosting": ("PhysicsSandbox", "Hosting"),
    "GridGame.Multiplayer.Protocol": ("Multiplayer.Protocol", "Hosting", "GridGame.Hosting"),
    "PhysicsSandbox.Multiplayer.Protocol": ("Multiplayer.Protocol", "Hosting", "Physics"),
    "Examples.Runner": ("Headless", "Physics.Jolt", "GridGame.Hosting", "PhysicsSandbox.Hosting", "Save.Tools", "Save.Storage"),
    "Fsm.Sample": ("Fsm",),
    "GridGame.Server": ("GridGame.Multiplayer.Protocol", "Server.Rooms", "Server", "GridGame.Hosting"),
    "PhysicsSandbox.Server": ("Server.Rooms", "PhysicsSandbox.Multiplayer.Protocol", "PhysicsSandbox"),
    "Examples.GameServer": ("PhysicsSandbox.Server", "GridGame.Server", "PhysicsSandbox.Hosting", "Physics.Jolt", "Headless"),
}
EXAMPLES = {
    **{name: "examples" for name in ("GridGame", "PhysicsSandbox", "GridGame.Hosting", "PhysicsSandbox.Hosting",
                                      "GridGame.Multiplayer.Protocol", "PhysicsSandbox.Multiplayer.Protocol",
                                      "Examples.Runner", "Fsm.Sample")},
    "GridGame.Server": "examples/server/GridGame", "PhysicsSandbox.Server": "examples/server/PhysicsSandbox",
    "Examples.GameServer": "examples/server/GridGame",
}
RUNTIME = {
    "UnityCore.Save": ("AiNative.UnityCore", "UniTask", "AiNative.Save.dll", "AiNative.Save.Storage.dll"),
    "UnityCore.Localization.Assets": ("AiNative.Unity.Localization", "AiNative.UnityCore.Assets", "UniTask", "AiNative.Localization.dll"),
    "Unity.Localization.TMP": ("AiNative.Unity.Localization", "Unity.TextMeshPro"),
    "Unity.Localization.Toolkit": ("AiNative.Unity.Localization",),
    "Unity.Localization.Input": ("AiNative.Unity.Localization", "AiNative.UnityCore.Input.UI", "AiNative.Unity.Input", "Unity.InputSystem", "AiNative.Input.dll"),
    "Unity.Localization": ("UnityEngine.UI", "AiNative.Localization.dll"),
    "UnityCore.Localization": ("AiNative.Unity.Localization", "AiNative.UnityCore", "UniTask", "AiNative.Localization.dll"),
    "UnityCore.Input": ("AiNative.Unity.Input", "AiNative.UnityCore", "UniTask", "AiNative.Input.dll"),
    "UnityCore.Input.UI": ("AiNative.Unity.Input", "UnityEngine.UI", "Unity.InputSystem", "AiNative.Input.dll"),
    "Unity.Input": ("Unity.InputSystem", "AiNative.Input.dll"),
    "Unity": ("AiNative.Core.dll", "AiNative.Hosting.dll", "System.Text.Json.dll"),
    "Unity.Multiplayer": ("AiNative.UnityCore.Network", "UniTask", "AiNative.Multiplayer.Protocol.dll",
                          "Google.Protobuf.dll", "AiNative.Hosting.dll", "System.Text.Json.dll"),
    "UnityCore": ("UniTask",),
    "UnityCore.Config": ("AiNative.UnityCore", "AiNative.UnityCore.Assets", "UniTask", "AiNative.Config.dll"),
    "UnityCore.ThreeC": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.Audio": ("AiNative.UnityCore", "UniTask", "FMODUnity"),
    "UnityCore.Assets": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.Network": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.UI": ("AiNative.UnityCore", "AiNative.UnityCore.Assets", "UnityEngine.UI", "UniTask"),
}


# 测试程序集分别核验无头协议、服务器生命周期和规则快照，不给生产适配开放内部状态。
TEST_FRIENDS = {
    "PhysicsSandbox.Hosting": "AiNative.Tests", "GridGame.Server": "AiNative.Server.Tests",
    "Headless": "AiNative.Tests",
    "Server": "AiNative.Server.Tests", "Server.Rooms": "AiNative.Server.Tests",
}


def check_layers(game):
    for layer in ("Rules", "Hosting"):
        name = "Game." + layer
        project = game / layer / (name + ".csproj")
        allowed = {"Core", "Physics"} if layer == "Rules" else {"Hosting", "Physics.Jolt"}
        paths = {game / f"Framework/src/AiNative.{dep}/AiNative.{dep}.csproj" for dep in allowed}
        if layer == "Hosting":
            paths.add(game / "Rules/Game.Rules.csproj")
        if not project.is_file():
            yield f"{name}: missing project"
            continue
        tree = ET.parse(project)
        required_projects = {"AiNative.Core"} if layer == "Rules" else {"Game.Rules", "AiNative.Hosting"}
        linked = f"../Unity/Assets/Game/{layer}/**/*.cs"
        if [n.get("Include") for n in tree.iter("Compile")] != [linked]:
            yield f"{name}: compile the shared sources in {linked}"
        for item in tree.iter():
            ref = item.get("Include", "").replace("\\", "/")
            if item.tag == "ProjectReference":
                required_projects.discard(Path(ref).stem)
            if item.tag in ("Reference", "PackageReference", "InternalsVisibleTo") or (
                    item.tag == "ProjectReference" and (project.parent / ref).resolve() not in paths):
                yield f"{name}: unexpected {item.tag} {ref}"
        for missing in sorted(required_projects):
            yield f"{name}: missing project dependency {missing}"
        path = game / "Unity/Assets/Game" / layer / (name + ".asmdef")
        if not path.is_file():
            yield f"{name}: missing assembly"
            continue
        asm = json.loads(path.read_bytes())
        if asm["name"] != name or not asm.get("noEngineReferences") or not asm.get("overrideReferences"):
            yield f"{name}: require isolated precompiled references and no engine"
        required = {"AiNative.Core.dll"}
        refs = set()
        if layer == "Hosting":
            refs.add("Game.Rules")
            required.update(("AiNative.Hosting.dll", "System.Text.Json.dll"))
        if any("AiNative.Physics" in item.get("Include", "") for item in tree.iter("ProjectReference")):
            required.add("AiNative.Physics.dll")
            if layer == "Hosting":
                required.add("AiNative.Physics.Jolt.dll")
        rules = game / "Unity/Assets/Game/Rules/Game.Rules.asmdef"
        guids = {assembly_guid(rules): "Game.Rules"}
        references = [resolve(ref, guids) for ref in asm.get("references", [])]
        if set(references) != refs or set(asm.get("precompiledReferences", [])) != required:
            yield f"{name}: unexpected assembly references in {path}"


# Installed versions are locked by NuGet. These sets govern which direct packages belong here.
PACKAGES = {
    "Config": {"System.Text.Json"}, "Hosting": {"System.Text.Json"}, "Save": {"System.Text.Json"},
    "Config.Tool": {"DocumentFormat.OpenXml"}, "Server": {"NLog"}, "Server.Protocol": {"Grpc.Tools"},
    **{name: {"Google.Protobuf", "Grpc.Tools"} for name in
       ("Multiplayer.Protocol", "GridGame.Multiplayer.Protocol", "PhysicsSandbox.Multiplayer.Protocol")},
}

TEMPLATE_HOSTS = {
    "templates/features/physics/Runner/AiNative.Physics.targets": {"AiNative.Physics.Jolt"},
    "templates/singleplayer/Runner/Runner.csproj": {"Game.Hosting", "AiNative.Headless"},
    "templates/features/multiplayer/Server/Server.csproj": {"Game.Hosting", "AiNative.Config", "AiNative.Server.Rooms"},
}


def check_project(path, allowed, edges):
    name = path.stem.removeprefix("AiNative.")
    for element in ET.parse(path).iter():
        kind = element.tag.split("}")[-1]
        ref = element.get("Include", "").replace("\\", "/")
        if kind == "InternalsVisibleTo" and ref != TEST_FRIENDS.get(name):
            yield f"{path.name}: unexpected friend {ref}"
        if kind == "ProjectReference":
            target = (path.parent / ref.removeprefix("$(MSBuildThisFileDirectory)")).resolve()
            edges.add(target)
            if target not in allowed:
                yield f"{path.name}: unexpected project reference {ref}"
        if kind == "Reference" or (kind == "PackageReference" and ref not in PACKAGES.get(name, ())):
            yield f"{path.name}: unexpected {kind} {ref}"
    for source in sources(path.parent):
        for friend in friends(source):
            if friend != TEST_FRIENDS.get(name):
                yield f"{source}: unexpected friend {friend}"


def sources(folder):
    for path in folder.rglob("*.cs"):
        if not {"obj", "bin"}.intersection(path.relative_to(folder).parts):
            yield path


def check_projects():
    starter = ROOT / "templates/singleplayer"
    if starter.exists():
        yield from check_layers(starter)
    for relative, refs in TEMPLATE_HOSTS.items():
        path = ROOT / relative
        if path.exists():
            allowed = {(path.parent.parent / (f"Framework/src/{ref}/{ref}.csproj" if ref.startswith("AiNative.")
                                              else "Hosting/Game.Hosting.csproj")).resolve() for ref in refs}
            yield from check_project(path, allowed, set())
    graph = {}
    # Walk the .NET directories only, never generated Unity projects or their Library.
    folders = [ROOT / "src", *(p for p in (ROOT / "examples").glob("*") if p.name != "unity")]
    for folder in sorted(folders):
        for path in sorted(folder.rglob("*.csproj")):
            if {"obj", "bin"}.intersection(path.relative_to(ROOT).parts):
                continue
            name = path.stem.removeprefix("AiNative.")
            if name not in PROJECTS:
                yield f"{path.name}: specify direct project dependencies in PROJECTS"
                continue
            allowed = {project_path(dep) for dep in PROJECTS[name]}
            graph[path] = set()
            yield from check_project(path, allowed, graph[path])
    yield from cycles(graph, "project")


def project_path(name):
    folder = EXAMPLES.get(name, "src")
    return (ROOT / folder / f"AiNative.{name}/AiNative.{name}.csproj").resolve()


def check_packages():
    yield from check_unity(ROOT, RUNTIME)


if __name__ == "__main__":
    errors = [*check_projects(), *check_packages()]
    if errors:
        raise SystemExit("\n".join(errors))
    print("Project and Unity runtime reference checks passed.")
