#!/usr/bin/env python3
"""Exercise the generated game's UI using two Mac player processes and a running local Gateway."""
import argparse
import plistlib
import subprocess
import tempfile
import time
from contextlib import ExitStack
from pathlib import Path


def run(app: Path, port: int, initial: int, step: int, output: Path, *, batchmode: bool = False) -> None:
    output.mkdir(parents=True, exist_ok=False)
    with (app / "Contents/Info.plist").open("rb") as plist:
        executable = app / "Contents/MacOS" / plistlib.load(plist)["CFBundleExecutable"]
    flags = ["-batchmode"] if batchmode else []
    players = {}
    with ExitStack() as cleanup:
        for role in ("host", "guest"):
            player = subprocess.Popen([str(executable), *flags, "-screen-fullscreen", "0", "-screen-width", "880",
                                       "-screen-height", "600", "-logFile", str(output / f"{role}.log"),
                                       "-roomSmokeRole", role, "-roomSmokeDirectory", str(output),
                                       "-roomPort", str(port), "-roomInitialScore", str(initial), "-roomScoreStep", str(step)],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            players[role] = player
            cleanup.callback(stop, player)
        deadline = time.monotonic() + 150
        while time.monotonic() < deadline:
            for role, player in players.items():
                failure = output / f"{role}-failed"
                if failure.exists():
                    raise RuntimeError(failure.read_text() + f"\nLogs in {output}")
                if player.poll() is not None and not (output / f"{role}-passed").exists():
                    raise RuntimeError(f"{role} exited before finishing. See {output / (role + '.log')}")
            if all((output / f"{role}-passed").exists() for role in players):
                for player in players.values():
                    if player.wait(timeout=15):
                        raise RuntimeError(f"Player exited with an error. Logs in {output}")
                print(f"Two Mac players completed two rooms. Logs in {output}")
                return
            time.sleep(0.2)
        raise TimeoutError(f"Mac players did not complete. Check -roomSmokeBuild and use --batchmode on a locked Mac. Logs in {output}")


def stop(player: subprocess.Popen) -> None:
    if player.poll() is None:
        player.terminate()
        try:
            player.wait(timeout=5)
        except subprocess.TimeoutExpired:
            player.kill()
            player.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("--port", type=int, default=18082)
    parser.add_argument("--initial-score", type=int, default=0)
    parser.add_argument("--score-step", type=int, default=1)
    parser.add_argument("--batchmode", action="store_true", help="run the Mac UI tests without foreground windows")
    parser.add_argument("--output", type=Path, help="new directory for player logs and assertions")
    args = parser.parse_args()
    root = args.output or Path(tempfile.mkdtemp(prefix="game-room-smoke-")) / "results"
    run(args.app.resolve(), args.port, args.initial_score, args.score_step, root.resolve(), batchmode=args.batchmode)
