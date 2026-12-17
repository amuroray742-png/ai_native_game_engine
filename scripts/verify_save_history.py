"""Q83. Run a frozen V1 profile through two upgrades and three real process deaths."""
import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time
import uuid


FIXTURES = Path(__file__).resolve().parents[1] / "examples/data/save-history"


def prepare_fixture(target):
    raw = (FIXTURES / "basic-v1.json").read_bytes()
    expected = json.loads((FIXTURES / "expected.json").read_bytes())
    if hashlib.sha256(raw).hexdigest() != expected["sha256"]:
        raise ValueError("Changed historical save archive")
    target.mkdir(parents=True, exist_ok=False)
    for name, value in json.loads(raw).items():
        if not re.fullmatch(r"[A-F0-9]{64}|head-[01]|paired", name):
            raise ValueError("Unexpected historical profile entry")
        (target / name).write_bytes(base64.b64decode(value, validate=True))
    return expected


def stop_writer(command, cwd, stage):
    # Read one ready record while the child still holds the exclusive store lease.
    with (tempfile.TemporaryFile(mode="w+t", encoding="utf-8", errors="replace") as errors,
          subprocess.Popen(command, cwd=cwd, stdout=subprocess.PIPE, stderr=errors, text=True) as child):
        with ThreadPoolExecutor(max_workers=1) as pool:
            try:
                line = pool.submit(child.stdout.readline).result(timeout=30)
                if not line:
                    errors.seek(0)
                    raise ValueError(f"Writer exited before {stage}: {errors.read(4096)}")
                record = json.loads(line)
                if record["stage"] != stage or uuid.UUID(record["id"]).int == 0 or child.poll() is not None:
                    raise ValueError("Writer did not reach " + stage)
            finally:
                if child.poll() is None:
                    child.kill()
                child.wait(timeout=15)
    return record["id"]


def verify(output, runner):
    output.mkdir(parents=True, exist_ok=False)
    test_root = output.resolve() / "TestResults/save-history"
    if os.name == "nt":
        # Backup directory names include a commit ID and object names include a full SHA-256.
        test_root = Path("\\\\?\\" + str(test_root))
    script = ["dotnet", str(runner.resolve()), "save-history"]
    events = []

    def observe(profile, action, score, *arguments):
        # Windows may retain the child file lease briefly after process exit.
        for attempt in range(20):
            process = subprocess.run([*script, profile, action, *arguments], cwd=output, capture_output=True, timeout=30)
            if action != "inspect" or b"Unavailable" not in process.stderr or attempt == 19:
                break
            time.sleep(0.05)
        if process.returncode:
            raise ValueError(process.stderr.decode(errors="replace"))
        row = json.loads(process.stdout)
        expected_values = {key: expected[key] for key in ("other", "best", "slot", "point")}
        expected_values["score"] = expected[score]
        events.append(dict(profile=profile, action=action, expected=expected_values, actual=row))
        (output / "history.json").write_text(json.dumps(events, indent=2), encoding="utf-8")
        if any(row[k] != value for k, value in expected_values.items()):
            raise ValueError(f"Unexpected {profile} {action}: {row}")
        return row

    for name in ("first", "second"):
        expected = prepare_fixture(test_root / name / "profile-player")
        loaded = observe(name, "load", "before")
        if name == "first":
            for stage in ("BeforePublish", "Published"):
                sandbox = stage.lower()
                shutil.copytree(test_root / name, test_root / sandbox)
                commit = stop_writer([*script, sandbox, stage], output, stage)
                events.append(dict(interrupted=stage, id=commit, baseline=loaded["id"]))
                published = stage == "Published"
                actual = observe(sandbox, "inspect", "after" if published else "before")
                if (actual["id"] != (commit if published else loaded["id"]) or
                        actual["revision"] != loaded["revision"] + int(published) or
                        published and actual["parent"] != loaded["id"]):
                    raise ValueError("Incorrect post-crash commit lineage")
                if actual != observe(sandbox, "inspect", "after" if published else "before"):
                    raise ValueError("Second restart changed outcome")
                if not published:
                    replacement = stop_writer([*script, sandbox, "retry-published", commit], output, "Published")
                    events.append(dict(interrupted="retry-published", id=replacement, operation=commit))
                retried = observe(sandbox, "retry", "after", commit)
                if (not published and retried["id"] != replacement) or any(
                        retried != observe(sandbox, "retry", "after", commit) for _ in range(2)):
                    raise ValueError("A repeated retry changed the committed action")
                if (retried["parent"] != loaded["id"] or retried["revision"] != loaded["revision"] + 1 or
                        (retried["id"] == commit) != published or
                        retried != observe(sandbox, "inspect", "after")):
                    raise ValueError("Retry must apply the action exactly once")
        saved = observe(name, "save", "after")
        if saved["parent"] != loaded["id"] or saved != observe(name, "inspect", "after"):
            raise ValueError("Upgrade failed to survive restart")
        copy = observe(name, "roundtrip", "after")
        if (copy["summaries"] != {"a": str(expected["after"]), "b": str(expected["other"])} or
                copy["id"] == saved["id"] or copy != observe(name + "-copy", "inspect", "after") or
                saved != observe(name, "inspect", "after")):
            raise ValueError("Package round trip changed the source or failed to survive restart")
    if hashlib.sha256((FIXTURES / "basic-v1.json").read_bytes()).hexdigest() != expected["sha256"]:
        raise ValueError("Original fixture modified")
    return {"archive": expected["sha256"], "updates": 2, "kills": 3, "roundtrips": 2, "events": len(events)}
