import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import check_architecture


class ReferenceTests(unittest.TestCase):
    def test_runtime_cannot_depend_on_example_or_server(self):
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            path = Path(folder) / "packages/com.ainative.unity/Runtime/Unity.asmdef"
            path.parent.mkdir(parents=True)
            path.write_text(json.dumps({"name": "AiNative.Unity", "references": ["GridGame.Play"],
                                        "precompiledReferences": ["AiNative.Core.dll", "AiNative.Server.dll"]}))
            errors = list(check_architecture.check_packages())
            self.assertEqual(len(errors), 2)
            self.assertIn("GridGame.Play", errors[0])
            self.assertIn("AiNative.Server.dll", errors[1])

    def test_core_cannot_reference_hosting_or_add_packages(self):
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            for game in ("GridGame", "PhysicsSandbox"):
                path = Path(folder) / f"examples/AiNative.{game}/AiNative.{game}.csproj"
                path.parent.mkdir(parents=True)
                path.write_text("<Project/>")
            path = Path(folder) / "src/AiNative.Core/AiNative.Core.csproj"
            path.parent.mkdir(parents=True)
            path.write_text("""<Project><ItemGroup>
                <ProjectReference Include="../AiNative.Hosting/AiNative.Hosting.csproj" />
                <PackageReference Include="Google.Protobuf" />
                </ItemGroup></Project>""")
            errors = list(check_architecture.check_projects())
            self.assertEqual(len(errors), 2)
            self.assertIn("Hosting", errors[0])
            self.assertIn("Google.Protobuf", errors[1])

    def test_input_and_localization_are_portable_and_simulation_cannot_import_them(self):
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            for game in ("GridGame", "PhysicsSandbox"):
                path = Path(folder) / f"examples/AiNative.{game}/AiNative.{game}.csproj"
                path.parent.mkdir(parents=True)
                path.write_text("<Project/>")
            for service in ("Input", "Localization", "Save", "Save.Storage", "Save.Tools"):
                for project, dependency in ((service, "Hosting"), ("Core", service)):
                    path = Path(folder) / f"src/AiNative.{project}/AiNative.{project}.csproj"
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text(f'<Project><ItemGroup><ProjectReference Include="../AiNative.{dependency}/AiNative.{dependency}.csproj" /></ItemGroup></Project>')
                errors = list(check_architecture.check_projects())
                self.assertTrue(any(f"{service}.csproj:" in msg and "Hosting" in msg for msg in errors))
                self.assertTrue(any("Core.csproj:" in msg and service in msg for msg in errors))
                (Path(folder) / f"src/AiNative.{service}/AiNative.{service}.csproj").unlink()
                self.assertEqual(len(errors), 2)
