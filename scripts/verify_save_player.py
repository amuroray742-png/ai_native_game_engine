"""Build an isolated Windows IL2CPP player, migrate V1 via the menu and restart it."""
from pathlib import Path
import os
import shutil
import subprocess
import sys


def verify(folder):
    root = Path(__file__).resolve().parents[1]
    if folder.exists():
        raise ValueError("Use a new project name and output directory for the acceptance run")
    subprocess.run([sys.executable, "scripts/game.py", "create", str(folder), "--save", "--non-interactive"],
                   cwd=root, check=True)
    assets = folder / "Unity/Assets"
    (assets / "Editor").mkdir(exist_ok=True)
    shutil.copy(root / "tests/scaffold/SavePlayerProbe.cs", assets / "PlayerSave")
    shutil.copy(root / "tests/scaffold/SaveAcceptanceBuild.cs", assets / "Editor")
    for name in ("SaveSample.cs", "SaveSampleCodec.cs"):
        shutil.copy(root / "tests/scaffold" / name, assets / "PlayerSave")
    output = folder / "TestResults"
    output.mkdir(exist_ok=True)
    player = output / "Player/Game.exe"
    subprocess.run(["unity", "build", str(folder / "Unity"), "--target", "StandaloneWindows64",
                    "--execute-method", "SaveAcceptanceBuild.Build", "--timeout", "1800",
                    "--output", str(player), "--format", "json", "--log-file", str(output / "build.log")], check=True)
    for phase in ("upgrade", "restart"):
        log = output / f"{phase}.log"
        subprocess.run([str(player), "-batchmode", "-logFile", str(log)], timeout=100, check=True,
                       env=dict(os.environ, AINATIVE_SAVE_PHASE=phase))
        text = log.read_text(errors="replace")
        if "SAVE_OK " + phase not in text or "SAVE_CODEC_OK" not in text:
            raise RuntimeError(f"Missing success marker in {log}")
        print("SAVE_OK", phase)


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve())
