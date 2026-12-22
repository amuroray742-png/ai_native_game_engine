"""Verify that isolated Editor projects resolve their own package source copies."""
import json
import os
import re
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from unity_packages import copy_verification_project, local_packages, verification_workspace


class EditorVersionTests(unittest.TestCase):
    def test_examples_virtual_players_and_ci_match_template(self):
        root = Path(__file__).resolve().parents[1]
        examples = root / "examples/unity"
        template = (root / "templates/singleplayer/Unity/ProjectSettings/ProjectVersion.txt").read_text().splitlines()
        version = template[0].removeprefix("m_EditorVersion: ")
        self.assertTrue(template[1].startswith(f"m_EditorVersionWithRevision: {version} ("))
        for manifest in examples.glob("*/Packages/manifest.json"):
            with self.subTest(project=manifest.parents[1].name):
                settings = manifest.parents[1] / "ProjectSettings"
                self.assertEqual(template, (settings / "ProjectVersion.txt").read_text().splitlines())
        virtual = json.loads((examples / "GridGame/ProjectSettings/VirtualProjectsConfig.json").read_bytes())
        self.assertEqual(version, virtual["version"])
        workflow = (root / ".github/workflows/unity.yml").read_text(encoding="utf-8")
        self.assertRegex(workflow, rf"(?m)^ +runs-on:.*\bunity-{re.escape(version)}(?=[,\] ])")


class VerificationPathTests(unittest.TestCase):
    def test_macos_shader_paths_use_short_isolated_directories(self):
        with tempfile.TemporaryDirectory() as tmp, patch("sys.platform", "darwin"):
            root = Path(tmp).resolve()
            output = root / ("资源" * 24)
            output.mkdir()
            with patch.dict(os.environ, AINATIVE_CI_WORKSPACE=str(root)):
                workspace = verification_workspace(output)
            self.assertEqual(workspace, Path((output / "workspace.txt").read_text().strip()))
            self.assertTrue(workspace.is_dir())
            self.assertLess(len(os.fsencode(workspace / "examples/unity/AssetsDemo")), 147)
            self.assertNotEqual(workspace, root)

    def test_short_workspace_remains_beside_logs(self):
        with tempfile.TemporaryDirectory() as tmp, patch("sys.platform", "darwin"):
            output = Path(tmp).resolve()
            self.assertEqual(output / "workspace", verification_workspace(output))

    def test_macos_rejects_long_override_before_opening_editor(self):
        with tempfile.TemporaryDirectory() as tmp, patch("sys.platform", "darwin"):
            output = Path(tmp) / ("x" * 130)
            output.mkdir()
            with patch.dict(os.environ, AINATIVE_CI_WORKSPACE=str(output)):
                with self.assertRaisesRegex(ValueError, "AINATIVE_CI_WORKSPACE"):
                    verification_workspace(output)
            self.assertEqual([], list(output.iterdir()))


class InputPackageTests(unittest.TestCase):
    def test_input_ui_uses_the_device_assembly_without_requiring_unitycore(self):
        package = Path(__file__).resolve().parents[1] / "packages/com.ainative.unitycore.input.ui"
        manifest = json.loads((package / "package.json").read_bytes())
        self.assertEqual(manifest["name"], package.name)
        self.assertEqual(set(manifest["dependencies"]), {"com.ainative.unitycore.input", "com.unity.ugui"})
        path = package / "Runtime/AiNative.UnityCore.Input.UI.asmdef"
        assembly = json.loads(path.read_bytes())
        self.assertEqual(assembly["name"], path.stem)
        self.assertIn("AiNative.Unity.Input", assembly["references"])

    def test_input_package_keeps_unitycore_optional(self):
        package = Path(__file__).resolve().parents[1] / "packages/com.ainative.unitycore.input"
        manifest = json.loads((package / "package.json").read_bytes())
        self.assertEqual(manifest["name"], package.name)
        dependencies = manifest["dependencies"]
        self.assertEqual(set(dependencies), {"com.unity.inputsystem", "com.unity.modules.jsonserialize"})
        assemblies = [json.loads(path.read_bytes()) for path in (package / "Runtime").rglob("*.asmdef")]
        self.assertCountEqual([asm["name"] for asm in assemblies], ["AiNative.Unity.Input", "AiNative.UnityCore.Input"])
        adapter = next(asm for asm in assemblies if asm["name"] == "AiNative.UnityCore.Input")
        self.assertIn("AiNative.Unity.Input", adapter["references"])
        self.assertIn("AiNative.UnityCore", adapter["references"])
        symbols = {item["define"] for item in adapter["versionDefines"] if item["name"] == "com.ainative.unitycore"}
        self.assertTrue(symbols.intersection(adapter["defineConstraints"]))


class LocalPackageTests(unittest.TestCase):
    def setUp(self):
        self.work = tempfile.TemporaryDirectory(prefix="ainative-package-test-")
        self.addCleanup(self.work.cleanup)
        self.root = Path(self.work.name).resolve()
        self.project = self.root / "source/examples/unity/Game"
        for directory in ("Assets", "Packages", "ProjectSettings"):
            (self.project / directory).mkdir(parents=True)
        self.name = "com.ainative.unity"
        self.package = self.root / "source/packages" / self.name
        self.package.mkdir(parents=True)
        (self.package / "package.json").write_text(json.dumps({"name": self.name}), encoding="utf-8")
        (self.package / "Example.cs").write_text("original", encoding="utf-8")
        manifest = {"dependencies": {self.name: "file:../../../../packages/" + self.name}}
        (self.project / "Packages/manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

    def test_relocated_project_resolves_isolated_sources(self):
        copy = copy_verification_project(self.project, self.root / "verification")
        package = local_packages(copy)[self.name]
        self.assertEqual(package, self.root / "verification/packages" / self.name)
        (self.package / "Example.cs").write_text("changed", encoding="utf-8")
        self.assertEqual((package / "Example.cs").read_text(encoding="utf-8"), "original")
        self.assertEqual((copy / "Packages/manifest.json").read_bytes(),
                         (self.project / "Packages/manifest.json").read_bytes())

    def test_embedded_override_is_rejected_without_deleting_edits(self):
        embedded = self.project / "Packages" / self.name
        embedded.mkdir()
        edit = embedded / "Example.cs"
        edit.write_text("local edit", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "shadows"):
            local_packages(self.project)
        self.assertEqual(edit.read_text(encoding="utf-8"), "local edit")

    def test_game_repository_can_reference_its_pinned_submodule(self):
        project = self.root / "My game/Unity"
        for folder in ("Assets", "Packages", "ProjectSettings"):
            (project / folder).mkdir(parents=True)
        package = project.parent / "Framework/packages" / self.name
        package.parent.mkdir(parents=True)
        self.package.rename(package)
        reference = "file:../../Framework/packages/" + self.name
        (project / "Packages/manifest.json").write_text(
            json.dumps({"dependencies": {self.name: reference}}), encoding="utf-8")
        self.assertEqual(local_packages(project)[self.name], package)
        copy = copy_verification_project(project, self.root / "verification")
        self.assertEqual(local_packages(copy)[self.name], self.root / "verification/packages" / self.name)


if __name__ == "__main__":
    unittest.main()
