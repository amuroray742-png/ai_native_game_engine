import json
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

from verify_shader_collection import archive_collection, lifetime_result, LIFETIME_TESTS


class CollectionEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.output = Path(temp.name)
        self.root = self.output / "ShaderAutoVerification"

    def warmup(self, backend, run="first", **changes):
        folder = self.root / f"{backend}-{run}"
        folder.mkdir(parents=True, exist_ok=True)
        evidence = dict(backend=backend, variants=35, warmedUp=True, unloaded=True, platform="StandaloneOSX")
        evidence.update(changes)
        (folder / "warmup.json").write_text(json.dumps(evidence))
        (folder / "catalog.json").write_text(json.dumps({"Platform": "StandaloneOSX"}))

    def test_each_reload_archives_only_its_own_builds(self):
        for mode in ("On", "Off"):
            for backend in ("Builtin", "ScriptableBuildPipeline"):
                self.warmup(backend, mode)
            target = self.output / mode
            archive_collection(self.root, target)
            self.assertFalse(self.root.exists())
            self.assertEqual({f"Builtin-{mode}", f"ScriptableBuildPipeline-{mode}"}, {p.name for p in target.iterdir()})

    def test_rejects_missing_and_stale_backend(self):
        self.warmup("Builtin")
        with self.assertRaises(RuntimeError):
            archive_collection(self.root, self.output / "missing")
        self.warmup("ScriptableBuildPipeline")
        self.warmup("Builtin", "stale")
        with self.assertRaises(RuntimeError):
            archive_collection(self.root, self.output / "mixed")

    def test_rejects_incomplete_or_wrong_target(self):
        self.warmup("Builtin")
        for change in (dict(unloaded=False), dict(warmedUp=False), dict(variants=0), dict(platform="StandaloneWindows64")):
            with self.subTest(change=change):
                self.warmup("ScriptableBuildPipeline", **change)
                with self.assertRaises(RuntimeError):
                    archive_collection(self.root, self.output / "bad")

    def test_previous_suite_cannot_skip_restarting_during_close(self):
        report = self.output / "previous.xml"
        root = ET.Element("test-run", result="Passed")
        for method in sorted(LIFETIME_TESTS - {"RestartDuringClose"}):
            ET.SubElement(root, "test-case", result="Passed", methodname=method)
        ET.ElementTree(root).write(report)
        with self.assertRaises(RuntimeError):
            lifetime_result(report)

    def test_previous_suite_cannot_skip_held_batch_reuse(self):
        report = self.output / "fourth.xml"
        root = ET.Element("test-run", result="Passed")
        for method in sorted(LIFETIME_TESTS - {"HeldBatchReusedUntilLastClose"}):
            ET.SubElement(root, "test-case", result="Passed", methodname=method)
        ET.ElementTree(root).write(report)
        with self.assertRaises(RuntimeError):
            lifetime_result(report)

    def test_strict_player_requires_both_merged_backends_for_each_reload(self):
        from verify_assets_metal import merged_inputs
        for mode in ("On", "Off"):
            for backend in ("Builtin", "ScriptableBuildPipeline"):
                self.warmup(backend, mode, domainReload=mode)
                catalog = self.root / f"{backend}-{mode}" / "catalog.json"
                catalog.write_text(json.dumps({"Platform": "StandaloneOSX",
                                               "Assets": [{"Path": f"Assets/Probe-{mode}/Merged.shadervariants"}]}))
            (self.root / "Merged.shadervariants.generation.json").write_text('{"Variants":35}')
            archive_collection(self.root, self.output / ("artifacts-" + mode))
        self.assertEqual(4, len(merged_inputs(self.output)))
        folder = self.output / "artifacts-On"
        generation = folder / "Merged.shadervariants.generation.json"
        generation.write_text('{"Variants":34}')
        with self.assertRaises(RuntimeError):
            merged_inputs(self.output)
        generation.write_text('{"Variants":35}')
        catalog = folder / "Builtin-On/catalog.json"
        saved = catalog.read_text()
        catalog.write_text(saved.replace("Merged", "Recorded"))
        with self.assertRaises(RuntimeError):
            merged_inputs(self.output)
        catalog.write_text(saved.replace("Probe-On", "Probe-Off"))
        with self.assertRaises(RuntimeError):
            merged_inputs(self.output)
        catalog.write_text(saved)
        warmup = folder / "Builtin-On/warmup.json"
        warmup.write_text(warmup.read_text().replace('"On"', '"Off"'))
        with self.assertRaises(RuntimeError):
            merged_inputs(self.output)
        (folder / "Builtin-On/warmup.json").unlink()
        with self.assertRaises(RuntimeError):
            merged_inputs(self.output)

    def test_lifetime_run_requires_all_distinct_cases(self):
        report = self.output / "lifetime.xml"
        root = ET.Element("test-run", result="Passed")
        for method in sorted(LIFETIME_TESTS):
            ET.SubElement(root, "test-case", result="Passed", methodname=method)
        ET.ElementTree(root).write(report)
        self.assertEqual("Passed", lifetime_result(report)["result"])
        for change in ({"result": "Skipped"}, {"result": "Failed"}, {"methodname": root[1].get("methodname")}):
            with self.subTest(change=change):
                root[0].attrib.update(change)
                ET.ElementTree(root).write(report)
                with self.assertRaises(RuntimeError):
                    lifetime_result(report)
                root[0].set("result", "Passed")
