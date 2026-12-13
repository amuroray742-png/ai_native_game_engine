"""Build the native bridge once per framework commit and host platform."""
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile

from build_native import JOLT_COMMIT, JOLTC_COMMIT, native_revision
from game_files import exclusive


def host_library():
    systems = {"Windows": ("win-x64", "ainative_jolt.dll"), "Linux": ("linux-x64", "libainative_jolt.so")}
    if platform.machine().lower() not in ("amd64", "x86_64") or platform.system() not in systems:
        raise ValueError("Jolt requires Windows x64 or Linux x64.")
    return systems[platform.system()]


def compatible_native(directory, rid, library, *, revision=None):
    """Check platform, pinned dependencies and ABI even for local uncommitted builds."""
    manifest = json.loads((directory / "native-build.json").read_bytes())
    return ((revision is None or manifest["frameworkRevision"] == revision)
            and manifest["rid"] == rid and manifest["abi"] == 5
            and manifest["joltCommit"] == JOLT_COMMIT and manifest["joltcCommit"] == JOLTC_COMMIT
            and manifest["binaryHash"] == hashlib.sha256((directory / library).read_bytes()).hexdigest())


def valid_native(directory, revision, rid, library):
    try:
        return (compatible_native(directory, rid, library, revision=revision)
                and all((directory / name).is_file() for name in ("Jolt-LICENSE.txt", "joltc-LICENSE.txt")))
    except (OSError, ValueError, KeyError, TypeError):
        return False


def native_files(framework):
    rid, library = host_library()
    revision = native_revision(framework)
    if not revision:
        raise ValueError("Jolt requires the pinned Framework inputs: check git status in native/jolt and scripts/build_native.py.")
    base = Path(os.environ.get("LOCALAPPDATA") or os.environ.get("XDG_CACHE_HOME") or Path.home() / ".cache")
    cache = base / "AiNative" / "native" / revision / rid
    with exclusive(cache.parent / (rid + ".lock"), wait=True):
        if not valid_native(cache, revision, rid, library):
            with tempfile.TemporaryDirectory(prefix="jolt-") as temp:
                source = framework / "artifacts/native" / rid
                if not valid_native(source, revision, rid, library):
                    subprocess.run([sys.executable, str(framework / "scripts/build_native.py"), "--artifacts", temp],
                                   cwd=framework, check=True)
                    source = Path(temp) / "native" / rid
                if not valid_native(source, revision, rid, library):
                    raise ValueError(f"Invalid native build for {revision} {rid}: {source}")
                cache.mkdir(parents=True, exist_ok=True)
                for name in (library, "Jolt-LICENSE.txt", "joltc-LICENSE.txt", "native-build.json"):
                    shutil.copyfile(source / name, cache / name)
    return rid, library, cache
