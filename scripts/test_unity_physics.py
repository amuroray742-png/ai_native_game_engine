import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from build_native import JOLT_COMMIT, JOLTC_COMMIT
import unity_physics


class DesktopBridgeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.native = self.root / "artifacts/native/win-x64"
        self.native.mkdir(parents=True)
        self.library = self.native / "ainative_jolt.dll"
        self.library.write_bytes(b"test bridge")
        self.manifest = self.native / "native-build.json"
        self.valid = dict(abi=5, rid="win-x64", joltCommit=JOLT_COMMIT, joltcCommit=JOLTC_COMMIT,
                          binaryHash=hashlib.sha256(self.library.read_bytes()).hexdigest())
        self.manifest.write_text(json.dumps(self.valid))

    def validate(self):
        unity_physics.validate_desktop_bridge(self.native, self.library.name)

    def test_valid_local_build_does_not_require_a_git_revision(self):
        self.validate()

    def test_invalid_desktop_manifest(self):
        for key, value in dict(abi=4, rid="osx-arm64", joltCommit="old", joltcCommit="old", binaryHash="wrong").items():
            with self.subTest(key=key), self.assertRaisesRegex(RuntimeError, "build_native.py"):
                self.manifest.write_text(json.dumps({**self.valid, key: value}))
                self.validate()
        for contents in ("{", "{}", "null"):
            with self.subTest(contents=contents), self.assertRaises(RuntimeError):
                self.manifest.write_text(contents)
                self.validate()
        self.manifest.unlink()
        with self.assertRaises(RuntimeError):
            self.validate()

    def test_missing_and_modified_library(self):
        self.library.write_bytes(b"modified")
        with self.assertRaises(RuntimeError):
            self.validate()
        self.library.unlink()
        with self.assertRaises(RuntimeError):
            self.validate()

    def test_old_abi_with_matching_hash_fails_before_copy_or_publish(self):
        self.manifest.write_text(json.dumps({**self.valid, "abi": 4}))
        with (patch.object(unity_physics, "ROOT", self.root),
              patch.object(unity_physics, "local_packages"),
              patch("platform.system", return_value="Windows"),
              patch("platform.machine", return_value="AMD64"),
              patch.object(unity_physics, "copy") as copy,
              patch("subprocess.run") as run):
            with self.assertRaisesRegex(RuntimeError, "ABI 5"):
                unity_physics.prepare()
            run.assert_not_called()
            copy.assert_not_called()
