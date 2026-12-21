"""Compile ordinary and acceptance scripts for both standalone demonstration projects."""
import argparse
from pathlib import Path
import shutil
import subprocess

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT


def verify(output):
    output.mkdir(parents=True, exist_ok=False)
    for demo in ("UIDemo", "AssetsDemo"):
        folder = output / demo
        folder.mkdir()
        workspace = verification_workspace(folder)
        project = copy_verification_project(ROOT / "examples/unity" / demo, workspace)
        shutil.copyfile(ROOT / "scripts/unity/DemoPlayerAudit.cs", project / "Assets/Editor/DemoPlayerAudit.cs")
        log = folder / "player-scripts.log"
        subprocess.run(["unity", "run", project, "--timeout", "700", "--format", "json", "--log-file", log,
                        "--no-tail", "--", "-nographics", "-executeMethod", "DemoPlayerAudit.Verify"], check=True)
        markers = [line for line in log.read_text(errors="replace").splitlines()
                   if line.startswith(f"DEMO_AUDIT_OK {demo} ")]
        if [line.split()[-1] for line in markers] != ["acceptance=False", "acceptance=True"]:
            raise RuntimeError(f"Missing Player script compilation evidence for {demo}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    verify(parser.parse_args().output.resolve())
