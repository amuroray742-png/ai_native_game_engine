"""Publish a complete set of scaffold edits after validation and dependency builds."""
from contextlib import contextmanager
import errno
import json
import os
import shutil
import stat
import time
import uuid


@contextmanager
def exclusive(path, *, wait=False):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as handle:
        handle.seek(0)
        while True:
            try:
                if os.name == "nt":
                    import msvcrt
                    msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except OSError as error:
                if error.errno not in (errno.EACCES, errno.EAGAIN, errno.EDEADLK):
                    raise
                if not wait:
                    raise ValueError(f"Another scaffold operation is using {path}. Retry when it finishes.") from error
                time.sleep(0.25)
        yield  # Closing the handle releases the lock, including on process exit.


def atomic_write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(".scaffold-" + uuid.uuid4().hex)
    output = temporary.open("xb")
    try:
        with output:
            output.write(data)
        if path.exists():
            shutil.copymode(path, temporary)
        os.replace(temporary, path)
    finally:
        if temporary.exists():
            if os.name == "nt":
                temporary.chmod(stat.S_IWRITE)  # copymode also copied the target's read-only attribute.
            temporary.unlink()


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

    def remove(self, relative):
        path = self.root / relative
        if path.resolve() != path or not path.is_file():
            raise ValueError(f"Expected a project-owned file: {path}")
        self.edits[path] = path.read_bytes(), None

    def apply(self, *, after_write=None):
        written = []
        created_dirs = set()
        try:
            for path, (before, data) in self.edits.items():
                current = path.read_bytes() if path.exists() else None
                if current != before:
                    raise ValueError(f"File changed during preparation: {path}")
                if data is None:
                    path.unlink()
                else:
                    parent = path.parent
                    while not parent.exists():
                        created_dirs.add(parent)
                        parent = parent.parent
                    atomic_write(path, data)
                written.append(path)
            if after_write is not None:
                after_write()
        except BaseException:
            for path in reversed(written):
                before, _ = self.edits[path]
                if before is None:
                    path.unlink()
                else:
                    atomic_write(path, before)
            # 只回收本次产生的空目录。保留已有目录和并发写入者留下的文件。
            for folder in sorted(created_dirs, key=lambda value: len(value.parts), reverse=True):
                try:
                    folder.rmdir()
                except OSError as error:
                    if error.errno not in (errno.ENOENT, errno.ENOTEMPTY, errno.EEXIST):
                        raise
            raise
