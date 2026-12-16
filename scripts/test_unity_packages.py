"""Verify that isolated Editor projects resolve their own package source copies."""
import json
from pathlib import Path
import tempfile
import unittest

from unity_packages import copy_verification_project, local_packages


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
