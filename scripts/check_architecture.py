"""Check declared project and Unity runtime references without launching an Editor."""
import json
from pathlib import Path
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
# Each entry lists only direct references. Changes to a public boundary need an explicit review.
PROJECTS = {
    "Core": (),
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
}
RUNTIME = {
    "UnityCore.Save": ("AiNative.UnityCore", "UniTask", "AiNative.Save.dll", "AiNative.Save.Storage.dll"),
    "UnityCore.Localization.Assets": ("AiNative.Unity.Localization", "AiNative.UnityCore.Assets", "UniTask", "AiNative.Localization.dll"),
    "Unity.Localization.TMP": ("AiNative.Unity.Localization", "Unity.TextMeshPro"),
    "Unity.Localization.Toolkit": ("AiNative.Unity.Localization",),
    "Unity.Localization.Input": ("AiNative.Unity.Localization", "AiNative.UnityCore.Input.UI", "AiNative.Unity.Input", "Unity.InputSystem", "AiNative.Input.dll"),
    "Unity.Localization": ("UnityEngine.UI", "AiNative.Localization.dll"),
    "UnityCore.Input": ("AiNative.Unity.Input", "AiNative.UnityCore", "UniTask", "AiNative.Input.dll"),
    "UnityCore.Input.UI": ("AiNative.Unity.Input", "UnityEngine.UI", "Unity.InputSystem", "AiNative.Input.dll"),
    "Unity.Input": ("Unity.InputSystem", "AiNative.Input.dll"),
    "Unity": ("AiNative.Core.dll", "AiNative.Hosting.dll", "System.Text.Json.dll"),
    "Unity.Multiplayer": ("AiNative.UnityCore.Network", "UniTask"),
    "UnityCore": ("UniTask",),
    "UnityCore.Config": ("AiNative.UnityCore", "AiNative.UnityCore.Assets", "UniTask", "AiNative.Config.dll"),
    "UnityCore.ThreeC": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.Audio": ("AiNative.UnityCore", "UniTask", "FMODUnity"),
    "UnityCore.Assets": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.Network": ("AiNative.UnityCore", "UniTask"),
    "UnityCore.UI": ("AiNative.UnityCore", "AiNative.UnityCore.Assets", "UnityEngine.UI", "UniTask"),
}


def check_projects():
    paths = list((ROOT / "src").glob("*/*.csproj"))
    for game in ("GridGame", "PhysicsSandbox"):
        paths.append(ROOT / f"examples/AiNative.{game}/AiNative.{game}.csproj")
    for path in paths:
        name = path.stem.removeprefix("AiNative.")
        if name not in PROJECTS:
            yield f"{path.name}: specify direct project dependencies in PROJECTS"
            continue
        allowed = {ROOT / f"src/AiNative.{dep}/AiNative.{dep}.csproj" for dep in PROJECTS[name]}
        for element in ET.parse(path).iter():
            ref = element.get("Include", "").replace("\\", "/")
            if not ref:
                continue
            if element.tag == "ProjectReference" and (path.parent / ref).resolve() not in allowed:
                yield f"{path.name}: unexpected project reference {ref}"
            if element.tag == "Reference" or (element.tag == "PackageReference" and
                                               name in ("Core", "Input", "Localization", "Physics", "GridGame", "PhysicsSandbox")):
                yield f"{path.name}: unexpected {element.tag} {ref}"


def check_packages():
    for path in (ROOT / "packages").glob("com.ainative.*/Runtime/**/*.asmdef"):
        assembly = json.loads(path.read_bytes())
        name = assembly["name"].removeprefix("AiNative.")
        if name not in RUNTIME:
            yield f"{path.name}: specify runtime dependencies in RUNTIME"
            continue
        for ref in assembly.get("references", []) + assembly.get("precompiledReferences", []):
            if ref not in RUNTIME[name]:
                yield f"{path.name}: unexpected runtime reference {ref}"


if __name__ == "__main__":
    errors = [*check_projects(), *check_packages()]
    if errors:
        raise SystemExit("\n".join(errors))
    print("Project and Unity runtime reference checks passed.")
