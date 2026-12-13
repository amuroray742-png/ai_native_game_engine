"""Create a standalone game pinned to this framework checkout's Git commit."""
import argparse
from game_template import configure_challenge
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[1]


def git(directory, *args):
    return subprocess.check_output(["git", "-C", str(directory), *args], text=True).strip()


def framework_origin(override):
    url = override or git(ROOT, "config", "--get", "remote.origin.url")
    parsed = urlsplit(url)
    if parsed.scheme in ("http", "https") and (parsed.username is not None or parsed.query or parsed.fragment):
        raise ValueError("Use a framework URL without embedded credentials or query parameters.")
    if parsed.scheme in ("http", "https", "ssh", "git") and parsed.hostname:
        return url
    if re.fullmatch(r"(?:[\w.-]+@)?[\w.-]+:[^/\\].*", url) and not Path(url).drive:
        return url  # Git's user@host:path syntax
    raise ValueError("The game needs a portable framework URL. Supply --framework-url with its HTTPS or SSH address.")


def create(target, framework_url=None, features=(), preset="basic"):
    target = target.resolve()
    if target == ROOT or ROOT in target.parents:
        raise ValueError("Choose a game directory outside the framework checkout.")
    if target.exists() and (not target.is_dir() or any(target.iterdir())):
        raise ValueError(f"Choose an empty or new directory: {target}")

    revision = git(ROOT, "rev-parse", "HEAD")
    origin = framework_origin(framework_url)
    target.parent.mkdir(parents=True, exist_ok=True)
    # 在与目标同级的目录暂存。还原失败时请求的目标目录不受影响。
    with tempfile.TemporaryDirectory(prefix=".new-game-", dir=target.parent) as temporary:
        project = Path(temporary) / "game"
        project.mkdir()
        git(project, "init", "-q")
        # 从当前检出克隆，使本地提交也可用。可共享的远程地址保存在 .gitmodules 中，
        # 父仓库的 gitlink 记录精确的提交。
        git(project, "-c", "protocol.file.allow=always", "submodule", "add", "--quiet", "--", str(ROOT), "Framework")
        git(project / "Framework", "checkout", "--quiet", "--detach", revision)
        git(project, "submodule", "set-url", "Framework", origin)
        shutil.copytree(project / "Framework/templates/singleplayer", project, dirs_exist_ok=True)
        shutil.copyfile(project / "Framework/global.json", project / "global.json")
        settings = project / "Unity/ProjectSettings/ProjectSettings.asset"
        data = settings.read_text(encoding="utf-8").replace("__PRODUCT_GUID__", uuid.uuid4().hex)
        settings.write_bytes(data.replace("__PRODUCT_NAME__", json.dumps(target.name, ensure_ascii=False)).encode("utf-8"))
        configure_challenge(project, preset)
        if preset != "basic":
            (project / "game.json").write_text(json.dumps({"formatVersion": 1, "features": [], "template": preset}) + "\n")
        action = ["add", *features] if features else ["prepare"]
        subprocess.run([sys.executable, "Framework/scripts/game.py", *action], cwd=project, check=True)
        git(project, "add", "--all")
        # 发布前立即取得目标路径的独占创建权。
        if target.exists():
            target.rmdir()  # succeeds only if it is still empty
        project.rename(target)
    return target


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--framework-url", help="shareable framework repository URL for clones of the game")
    try:
        args = parser.parse_args()
        game = create(args.directory, args.framework_url)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Could not create game: {error}")
    print(f"Game ready: {game}\nOpen {game / 'Unity'} and play Assets/Scenes/Main.unity.")
