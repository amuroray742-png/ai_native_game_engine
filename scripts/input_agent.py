"""Drive one explicitly enabled local Unity client using JSON lines or an operation array."""
import argparse
import json
from pathlib import Path
import sys
import time


class LocalInput:
    def __init__(self, folder, alive=lambda: True):
        self.folder = folder
        self.alive = alive
        self.wait("ready", 60)

    def wait(self, name, seconds):
        path = self.folder / name
        end = time.monotonic() + seconds
        while not path.is_file():
            if not self.alive():
                raise RuntimeError("Client stopped")
            if time.monotonic() >= end:
                raise TimeoutError(name)
            time.sleep(.025)
        return path

    def send(self, operation):
        path = self.folder / "request.json"
        if path.exists() or (self.folder / "reply.json").exists():
            raise RuntimeError("Expected an empty mailbox")
        temp = self.folder / "request.tmp"
        with temp.open("x", encoding="utf-8") as stream:
            json.dump(operation, stream, allow_nan=False)
        temp.rename(path)
        reply = self.wait("reply.json", 5 + (operation.get("timeoutMs") or 5000) / 1000)
        result = json.loads(reply.read_bytes())
        reply.unlink()
        if result["id"] != operation["id"]:
            raise RuntimeError("Unexpected response id")
        return result

    def close(self):
        (self.folder / "disconnect").touch()


def drive(client, operations, output):
    try:
        for op in operations:
            result = client.send(op)
            print(json.dumps(result, ensure_ascii=False), file=output, flush=True)
            if not result["ok"]:
                raise RuntimeError(f"Input request {result['id']} failed: {result['reason']}")
            if op["op"] == "close":
                break
    finally:
        client.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("session", type=Path)
    parser.add_argument("--script", type=Path)
    args = parser.parse_args()
    steps = json.loads(args.script.read_bytes()) if args.script else (json.loads(line) for line in sys.stdin if line.strip())
    drive(LocalInput(args.session), steps, sys.stdout)
