"""Stop one local run using its exact manifest and the supervisor's retained process handles."""

import argparse
from pathlib import Path
import time
import uuid

from local_run import load, run_path, save


def stop(manifest, project=None):
    path = Path(manifest).absolute()
    run = run_path(path.parent.name, project)
    if path != run / "manifest.json" or path.resolve(strict=True) != path:
        raise ValueError("Expected artifacts/server/<run-id>/manifest.json in this checkout")
    state = load(path)
    if state["runId"] != run.name:
        raise ValueError("Manifest run ID does not match its directory")
    request_id = uuid.uuid4().hex
    if state["state"] == "ready":
        save(run / "stop-request.json", {"runId": run.name, "services": state["services"],
                                         "requestId": request_id})
    elif state["state"] not in ("stopping", "stopped", "failed"):
        raise RuntimeError("Run has not reached Ready")
    deadline = time.monotonic() + 160
    while time.monotonic() < deadline:
        state = load(path)
        if state["state"] == "stopped":
            return state["shutdown"]
        if state["state"] == "failed":
            raise RuntimeError(f"Run failed; see {path}")
        rejected = run / "stop-rejected.json"
        if rejected.exists() and load(rejected)["requestId"] == request_id:
            raise RuntimeError("Supervisor rejected mismatched process identities")
        time.sleep(0.1)
    raise TimeoutError(f"Supervisor has not confirmed shutdown; see {path}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", type=lambda path: Path(path).resolve())
    parser.add_argument("manifest")
    args = parser.parse_args()
    print(f"{len(stop(args.manifest, args.project))} roles stopped cleanly")
