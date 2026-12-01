"""Publish a complete set of scaffold edits after validation and dependency builds."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import tempfile


@contextmanager
def exclusive(path):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as handle:
        handle.seek(0)
        try:
            if os.name == "nt":
                import msvcrt
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as error:
            raise ValueError(f"Another scaffold operation is using {path}. Retry when it finishes.") from error
        yield  # Closing the handle releases the lock, including on process exit.


def atomic_write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as output:
        temporary = Path(output.name)
        try:
            output.write(data)
            output.close()
            os.replace(temporary, path)
        finally:
            output.close()
            temporary.unlink(missing_ok=True)


class Changes:
    def __init__(self, root):
        self.root = root
        self.edits = {}

    def write(self, relative, data, *, new=False, adopt_existing=False):
        path = self.root / relative
        if path.resolve() != path:
            raise ValueError(f"Expected a project-owned file: {path}")
        if new and path.exists():
            raise ValueError(f"File already exists: {path}")
        before = path.read_bytes() if path.exists() else None
        if adopt_existing and before is not None and before != data:
            raise ValueError(f"An existing file differs from the dependency being installed: {path}")
        if before != data:
            self.edits[path] = before, data

    def json(self, relative, value, *, new=False):
        self.write(relative, (json.dumps(value, indent=2, ensure_ascii=False) + "\n").encode(), new=new)

    def apply(self):
        written = []
        try:
            for path, (before, data) in self.edits.items():
                current = path.read_bytes() if path.exists() else None
                if current != before:
                    raise ValueError(f"File changed during preparation: {path}")
                atomic_write(path, data)
                written.append(path)
        except BaseException:
            for path in reversed(written):
                before, _ = self.edits[path]
                if before is None:
                    path.unlink()
                else:
                    atomic_write(path, before)
            raise
