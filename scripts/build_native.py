"""Build the pinned Jolt bridge. No globally installed packages or generated source."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import importlib.util

ROOT = Path(__file__).resolve().parents[1]
JOLTC_COMMIT = "2bbcf73b1bec261e0351814662922f1b4784454c"
JOLT_COMMIT = "e77f175595e64cb44218cc9d9d56fc365ad0e36a"


def run(args, **kwargs):
    subprocess.run([str(arg) for arg in args], check=True, **kwargs)


def native_revision(framework):
    dirty = subprocess.check_output(["git", "-C", str(framework), "status", "--porcelain", "--",
                                    "native/jolt", "scripts/build_native.py"])
    if dirty:
        return None  # A development build must not seed another checkout's pinned binary cache.
    return subprocess.check_output(["git", "-C", str(framework), "rev-parse", "HEAD"], text=True).strip()


def toolchain(system):
    environment = os.environ.copy()
    cmake = shutil.which("cmake")
    ninja = shutil.which("ninja")
    if system == "Windows":
        locator = Path(os.environ.get("ProgramFiles(x86)", "")) / "Microsoft Visual Studio/Installer/vswhere.exe"
        install = subprocess.check_output([str(locator), "-latest", "-products", "*", "-requires",
            "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath"],
            text=True).strip() if locator.is_file() else ""
        if not install:
            raise RuntimeError("Install Visual Studio Build Tools with Desktop development with C++ (MSVC x64).")
        visual_studio = Path(install)
        bundled = visual_studio / "Common7/IDE/CommonExtensions/Microsoft/CMake"
        cmake = cmake or str(bundled / "CMake/bin/cmake.exe")
        ninja = ninja or str(bundled / "Ninja/ninja.exe")
        setup = visual_studio / "Common7/Tools/VsDevCmd.bat"
        output = subprocess.check_output(
            f'cmd.exe /d /s /c ""{setup}" -arch=x64 -host_arch=x64 >nul && set"', text=True)
        for line in output.splitlines():
            if "=" in line and not line.startswith("="):
                key, value = line.split("=", 1)
                environment[key] = value
    elif not any(shutil.which(name) for name in (os.environ.get("CXX", "c++"), "g++", "clang++")):
        raise RuntimeError("Install a C++ compiler (g++ or clang++).")
    for name, path in (("CMake", cmake), ("Ninja", ninja)):
        if not path or not Path(path).is_file():
            raise RuntimeError(f"Install {name} for the Jolt native build.")
    return cmake, ninja, environment


def desktop_library(system, machine):
    if system == "Darwin" and machine == "arm64":
        rid, name = "osx-arm64", "libainative_jolt.dylib"
    elif system in ("Windows", "Linux") and machine in ("amd64", "x86_64"):
        rid, name = ("win-x64", "ainative_jolt.dll") if system == "Windows" else ("linux-x64", "libainative_jolt.so")
    else:
        raise RuntimeError(f"Unsupported Jolt target: {system} {machine}")
    return rid, name


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--jolt-source", type=Path, default=ROOT / "third_party/JoltPhysics")
    parser.add_argument("--joltc-source", type=Path, default=ROOT / "third_party/joltc")
    parser.add_argument("--artifacts", type=Path, default=ROOT / "artifacts")
    args = parser.parse_args()
    system = platform.system()
    machine = platform.machine().lower()
    rid, name = desktop_library(system, machine)
    cmake, ninja, environment = toolchain(system)
    source = args.jolt_source.resolve()
    if not source.exists():
        source.parent.mkdir(parents=True, exist_ok=True)
        run(["git", "clone", "--depth", "1", "--branch", "v5.6.0",
             "https://github.com/jrouwe/JoltPhysics.git", source])
    commit = subprocess.check_output(["git", "-C", str(source), "rev-parse", "HEAD"], text=True).strip()
    if commit != JOLT_COMMIT:
        raise RuntimeError("Jolt source must match the pinned commit")
    if subprocess.check_output(["git", "-C", str(source), "status", "--porcelain"], text=True).strip():
        raise RuntimeError("Jolt source has local changes")
    joltc = args.joltc_source.resolve()
    if not joltc.exists():
        joltc.parent.mkdir(parents=True, exist_ok=True)
        run(["git", "clone", "https://github.com/amerkoleci/joltc.git", joltc])
        run(["git", "-C", joltc, "checkout", "--detach", JOLTC_COMMIT])
    if subprocess.check_output(["git", "-C", str(joltc), "rev-parse", "HEAD"], text=True).strip() != JOLTC_COMMIT:
        raise RuntimeError("joltc source must match the pinned commit")
    if subprocess.check_output(["git", "-C", str(joltc), "status", "--porcelain"], text=True).strip():
        raise RuntimeError("joltc source has local changes")
    build = args.artifacts.resolve() / "native-build" / rid
    destination = args.artifacts.resolve() / "native" / rid
    destination.mkdir(parents=True, exist_ok=True)
    patch_path = ROOT / "native/jolt/prepare_source.py"
    spec = importlib.util.spec_from_file_location("jolt_restore_patch", patch_path)
    patch = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(patch)
    patched_body_manager = build / "patched/BodyManager.cpp"
    patched_hash = patch.prepare(source, patched_body_manager)
    patched_thread_pool = build / "patched/JobSystemThreadPool.cpp"
    thread_patch_hash = patch.prepare_thread_pool(source, patched_thread_pool)
    patched_joltc = build / "patched/joltc.cpp"
    patched_joltc.write_bytes(((joltc / "src/joltc.cpp").read_text(encoding="utf-8") +
                              '\n#include "joltc_extensions.inl"\n').encode())
    run([cmake, "-S", ROOT / "native/jolt", "-B", build, "-G", "Ninja",
         f"-DCMAKE_MAKE_PROGRAM={ninja}", "-DCMAKE_BUILD_TYPE=Release", f"-DJOLT_SOURCE_DIR={source.as_posix()}",
         f"-DJOLT_BODY_MANAGER={patched_body_manager.as_posix()}", f"-DJOLTC_SOURCE_DIR={joltc.as_posix()}",
         f"-DJOLTC_EXTENDED_SOURCE={patched_joltc.as_posix()}", f"-DJOLT_THREAD_POOL={patched_thread_pool.as_posix()}", "-DCMAKE_EXPORT_COMPILE_COMMANDS=ON"], env=environment)
    run([cmake, "--build", build, "--target", "ainative_jolt", "thread_start_probe", "--parallel", "8"], env=environment)
    probe_name = "thread_start_probe.exe" if system == "Windows" else "thread_start_probe"
    probe = subprocess.run([str(build / probe_name)], capture_output=True, timeout=30)
    (destination / "thread-start-probe.json").write_bytes(probe.stdout)
    (destination / "thread-start-probe.stderr.txt").write_bytes(probe.stderr)
    probe.check_returncode()
    shutil.copy2(build / name, destination / name)
    cache = (build / "CMakeCache.txt").read_text(encoding="utf-8")
    settings = {line.split(":", 1)[0]: line.split("=", 1)[1] for line in cache.splitlines()
                if ":BOOL=" in line or line.startswith(("CMAKE_BUILD_TYPE:", "CMAKE_CXX_COMPILER:", "CMAKE_CXX_FLAGS", "CMAKE_SHARED_LINKER_FLAGS"))}
    compile_commands = build / "compile_commands.json"
    shutil.copy2(compile_commands, destination / "compile_commands.json")
    compiler_files = sorted((build / "CMakeFiles").glob("*/CMakeCXXCompiler.cmake"))
    compiler = compiler_files[-1].read_text(encoding="utf-8")
    revision = native_revision(ROOT)
    manifest = {"frameworkRevision": revision, "joltCommit": commit, "rid": rid, "abi": 5, "joltcCommit": JOLTC_COMMIT, "workerThreads": {"min": 0, "max": 16},
                "joltcExtensionHash": hashlib.sha256((ROOT / "native/jolt/joltc_extensions.inl").read_bytes()).hexdigest(),
                "joltcExtensionHeaderHash": hashlib.sha256((ROOT / "native/jolt/joltc_extensions.h").read_bytes()).hexdigest(),
                "allocator": {"initialBytes": 16777216, "mallocFallback": True},
                "extendedJoltcHash": hashlib.sha256(patched_joltc.read_bytes()).hexdigest(), "settings": settings,
                "restorePatchHash": hashlib.sha256(patch_path.read_bytes()).hexdigest(),
                "patchedBodyManagerHash": patched_hash, "patchedThreadPoolHash": thread_patch_hash,
                "compilerIdentification": compiler,
                "compileCommandsHash": hashlib.sha256(compile_commands.read_bytes()).hexdigest(),
                "binaryHash": hashlib.sha256((destination / name).read_bytes()).hexdigest()}
    (destination / "native-build.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    shutil.copy2(source / "LICENSE", destination / "Jolt-LICENSE.txt")
    shutil.copy2(joltc / "LICENSE", destination / "joltc-LICENSE.txt")
    print(f"Native bridge ready: {destination / name}")


if __name__ == "__main__":
    main()
