import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import check_architecture


class ReferenceTests(unittest.TestCase):
    def test_public_capabilities_cover_every_unity_package(self):
        root = check_architecture.ROOT
        guide = (root / "docs/public-capabilities.md").read_text(encoding="utf-8")
        for package in sorted((root / "packages").glob("com.ainative.*/package.json")):
            name = json.loads(package.read_bytes())["name"]
            with self.subTest(name=name):
                row, = [line for line in guide.splitlines() if line.startswith(f"| `{name}` |")]
                cells = [part.strip() for part in row.strip("|").split("|")]
                self.assertEqual(len(cells), 6)
                self.assertTrue(all(cells))
                self.assertIn("](", cells[-1])

    def test_retired_static_pools_are_not_shipped(self):
        root = check_architecture.ROOT / "packages/com.ainative.unitycore/Runtime"
        self.assertFalse((root / "Pool").exists())
        self.assertFalse((root / "Pool.meta").exists())

    def test_fsm_is_an_optional_standard_library_only_project(self):
        self.assertEqual(check_architecture.PROJECTS.get("Fsm"), ())
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            root = Path(folder)
            project = root / "src/AiNative.Fsm/AiNative.Fsm.csproj"
            project.parent.mkdir(parents=True)
            for name in ("GridGame", "PhysicsSandbox"):
                game = root / f"examples/AiNative.{name}/AiNative.{name}.csproj"
                game.parent.mkdir(parents=True)
                game.write_text("<Project/>")
            project.write_text("<Project/>")
            self.assertEqual(list(check_architecture.check_projects()), [])
            project.write_text('<Project><ProjectReference Include="../AiNative.Core/AiNative.Core.csproj"/>'
                               '<PackageReference Include="External"/></Project>')
            self.assertEqual(len(list(check_architecture.check_projects())), 2)

    def test_changed_room_control_flow_uses_separate_lines(self):
        root = check_architecture.ROOT
        self.assertIn("csharp_preserve_single_line_blocks = false", (root / ".editorconfig").read_text(encoding="utf-8"))
        room = (root / "src/AiNative.Server.Rooms/HostedRoomState.cs").read_text(encoding="utf-8")
        self.assertNotIn("_inputs.Remove(item); item.Reply", room)

    def test_runtime_cannot_depend_on_example_or_server(self):
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            path = Path(folder) / "packages/com.ainative.unity/Runtime/Unity.asmdef"
            path.parent.mkdir(parents=True)
            path.write_text(json.dumps({"name": "AiNative.Unity", "references": ["GridGame.Play"],
                                        "overrideReferences": True, "precompiledReferences": [
                                            "AiNative.Core.dll", "AiNative.Hosting.dll", "System.Text.Json.dll",
                                            "AiNative.Server.dll"]}))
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


class CompleteBoundaryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        original = check_architecture.ROOT
        self.source = original
        patcher = patch.object(check_architecture, "ROOT", self.root)
        patcher.start()
        self.addCleanup(patcher.stop)
        for name in ("GridGame", "PhysicsSandbox"):
            self.write(f"examples/AiNative.{name}/AiNative.{name}.csproj", "<Project/>")

    def write(self, relative, data):
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(data, encoding="utf-8")
        return path

    def asm(self, name, refs=(), *, guid=None, base="examples/unity/Sample/Assets", **attrs):
        path = self.write(f"{base}/{name}/{name}.asmdef", json.dumps(dict(name=name, references=refs, **attrs)))
        if guid:
            self.write(str(path) + ".meta", "guid: " + guid + "\n")

    def test_example_edges_nuget_and_inline_friends(self):
        host = "examples/AiNative.GridGame.Hosting/AiNative.GridGame.Hosting.csproj"
        config = "src/AiNative.Hosting/AiNative.Hosting.csproj"
        self.write(host, '<Project><ProjectReference Include="../AiNative.GridGame/AiNative.GridGame.csproj"/></Project>')
        self.write(config, '<Project><PackageReference Include="System.Text.Json" Version="10.0.16"/></Project>')
        self.assertEqual([], list(check_architecture.check_projects()))
        self.write(host, '<Project><ProjectReference Include="../../src/AiNative.Server/AiNative.Server.csproj"/></Project>')
        self.write(config, '<Project><PackageReference Include="Other" Version="1.2.3"/></Project>')
        self.write("src/AiNative.Hosting/Sub/Leak.cs", '[assembly: System.Runtime.CompilerServices.InternalsVisibleToAttribute("Game.Play")]')
        errors = "\n".join(check_architecture.check_projects())
        for token in ("AiNative.Server", "Other", "Game.Play"):
            with self.subTest(token=token):
                self.assertIn(token, errors)

    def test_project_cycle_is_reported_even_when_one_edge_is_illegal(self):
        for name, target in [("Hosting", "Core"), ("Core", "Hosting")]:
            self.write(f"src/AiNative.{name}/AiNative.{name}.csproj",
                       f'<Project><ProjectReference Include="../AiNative.{target}/AiNative.{target}.csproj"/></Project>')
        self.assertRegex("\n".join(check_architecture.check_projects()), r"cycle.*Core.*Hosting.*Core")

    def test_template_runner_and_server_are_checked(self):
        for path in ("templates/singleplayer/Runner/Runner.csproj", "templates/features/multiplayer/Server/Server.csproj"):
            self.write(path, (self.source / path).read_text().replace("</Project>",
                       '<ProjectReference Include="../Framework/src/AiNative.Server.Host/AiNative.Server.Host.csproj"/></Project>'))
        errors = "\n".join(check_architecture.check_projects())
        for name in ("Runner.csproj", "Server.csproj"):
            self.assertIn(name, errors)

    def test_guid_resolves_before_applying_runtime_policy(self):
        guid = "1" * 32
        self.asm("AiNative.UnityCore", ["UniTask"], guid=guid, base="packages/com.ainative.unitycore/Runtime",
                 overrideReferences=True)
        self.asm("AiNative.UnityCore.ThreeC", ["GUID:" + guid, "GUID:f51ebe6a0ceec4240a699833d6309b23"],
                 base="packages/com.ainative.unitycore.3c/Runtime")
        self.assertEqual([], list(check_architecture.check_packages()))
        self.asm("Game.Play", ["GUID:" + "2" * 32])
        self.assertIn("2" * 32, "\n".join(check_architecture.check_packages()))
        self.asm("Game.Play", ["GUID:" + guid, "UniTask"])
        self.assertIn("mixed", "\n".join(check_architecture.check_packages()))
        self.asm("Other", guid=guid)
        self.assertIn("duplicate", "\n".join(check_architecture.check_packages()))

    def test_editor_test_and_acceptance_are_not_player_dependencies(self):
        for name, flags in [("A.Editor", dict(includePlatforms=["Editor"])),
                            ("TestSupport", dict(optionalUnityReferences=["TestAssemblies"])),
                            ("Probe.Acceptance", dict(defineConstraints=["AINATIVE_ACCEPTANCE"]))]:
            self.asm(name, guid="3"*32, **flags)
            for ref in (name, "GUID:" + "3"*32):
                with self.subTest(ref=ref, target=name):
                    self.asm("Player", [ref])
                    self.assertIn(name, "\n".join(check_architecture.check_packages()))
            (self.root / "examples/unity/Sample/Assets" / name / (name + ".asmdef")).unlink()
        self.asm("Player", precompiledReferences=["AiNative.Save.Tools.dll"])
        self.assertIn("AiNative.Save.Tools.dll", "\n".join(check_architecture.check_packages()))

    def test_separate_games_can_reuse_names_but_cycles_and_dangling_names_fail(self):
        self.asm("A", ["B"])
        self.asm("B")
        self.asm("A", base="examples/unity/Other/Assets")
        self.assertEqual([], list(check_architecture.check_packages()))
        self.asm("B", ["A"])
        self.assertRegex("\n".join(check_architecture.check_packages()), r"cycle.*A.*B.*A")
        self.asm("B", ["Missing"])
        self.assertIn("Missing", "\n".join(check_architecture.check_packages()))

    def test_required_dll_cannot_be_hidden_or_imported_implicitly(self):
        base = "packages/com.ainative.unitycore.save/Runtime"
        self.asm("AiNative.UnityCore.Save", ["AiNative.UnityCore", "UniTask"], base=base,
                 precompiledReferences=["AiNative.Save.dll"])
        self.write(base + "/Export.cs", '[assembly: InternalsVisibleTo("Partner")]')
        errors = "\n".join(check_architecture.check_packages())
        for token in ("AiNative.Save.Storage.dll", "overrideReferences", "Partner"):
            self.assertIn(token, errors)

    def test_special_assemblies_cannot_become_unconditional(self):
        for name, flags in [("UIDemo.Acceptance", {}), ("Game.Editor", {}), ("Game.PlayTests", {}),
                            ("Game.Rooms.Acceptance", {"defineConstraints": ["ROOM_UI_SMOKE || UNITY_STANDALONE_OSX"]})]:
            self.asm(name, **flags)
            self.assertIn(name, "\n".join(check_architecture.check_packages()))

    def test_runtime_references_follow_package_installation(self):
        for name in ("unitycore", "unitycore.3c"):
            base = "packages/com.ainative." + name
            self.write(base + "/package.json", json.dumps({"name": "com.ainative." + name, "dependencies": {}}))
            if name == "unitycore":
                self.asm("AiNative.UnityCore", ["UniTask"], base=base + "/Runtime", overrideReferences=True)
            else:
                self.asm("AiNative.UnityCore.ThreeC", ["AiNative.UnityCore", "UniTask"], base=base + "/Runtime")
        self.assertIn("com.ainative.unitycore", "\n".join(check_architecture.check_packages()))


    def test_known_player_entry_cannot_be_reclassified(self):
        for flags in (dict(includePlatforms=["Editor"]), dict(optionalUnityReferences=["TestAssemblies"]),
                      dict(defineConstraints=["AINATIVE_ACCEPTANCE"])):
            with self.subTest(flags=flags):
                self.asm("GridGame.Play", **flags)
                self.assertIn("GridGame.Play", "\n".join(check_architecture.check_packages()))

    def test_installed_closure_and_independent_template_features(self):
        self.write("packages/com.ainative.unitycore/package.json",
                   json.dumps({"name": "com.ainative.unitycore", "dependencies": {}}))
        self.asm("AiNative.UnityCore", ["UniTask"], base="packages/com.ainative.unitycore/Runtime",
                 overrideReferences=True)
        self.asm("GridGame.Play", ["AiNative.UnityCore"])
        manifest = "examples/unity/Sample/Packages/manifest.json"
        self.write(manifest, '{"dependencies": {}}')
        self.assertIn("AiNative.UnityCore", "\n".join(check_architecture.check_packages()))
        self.write(manifest, '{"dependencies": {"com.ainative.unitycore":"0.1.0"}}')
        self.assertEqual([], list(check_architecture.check_packages()))
        self.asm("Game.Rooms", base="templates/features/multiplayer/Unity/Assets")
        self.asm("Game.PlayerSave", base="templates/features/save/Unity/Assets")
        self.asm("Game.Play", ["Game.Rooms"], base="templates/singleplayer/Unity/Assets")
        self.assertIn("Game.Rooms", "\n".join(check_architecture.check_packages()))
        self.asm("Game.Play", base="templates/singleplayer/Unity/Assets")
        self.asm("Game.Rooms", ["Game.PlayerSave"], base="templates/features/multiplayer/Unity/Assets")
        self.assertIn("Game.PlayerSave", "\n".join(check_architecture.check_packages()))

    def test_development_and_test_defines_cannot_hide_player_entry(self):
        for symbol in ("DEVELOPMENT_BUILD", "UNITY_INCLUDE_TESTS"):
            self.asm("GridGame.Play", defineConstraints=[symbol])
            self.assertIn("GridGame.Play", "\n".join(check_architecture.check_packages()))

    def test_installing_feature_cannot_create_cycle_back_to_game_play(self):
        self.asm("Game.Play", guid="4"*32, base="templates/singleplayer/Unity/Assets")
        self.asm("Game.Rooms", ["GUID:" + "4"*32], base="templates/features/multiplayer/Unity/Assets")
        self.assertIn("cycle", "\n".join(check_architecture.check_packages()))

    def test_input_system_needs_a_package(self):
        self.asm("Game.Play", ["Unity.InputSystem"], base="templates/singleplayer/Unity/Assets")
        self.asm("Game.Rooms", base="templates/features/multiplayer/Unity/Assets")
        self.asm("Game.PlayerSave", base="templates/features/save/Unity/Assets")
        manifest = "templates/singleplayer/Unity/Packages/manifest.json"
        self.write(manifest, '{"dependencies":{}}')
        self.assertIn("com.unity.inputsystem", "\n".join(check_architecture.check_packages()))
        self.write(manifest, '{"dependencies":{"com.unity.inputsystem":"1.0.0"}}')
        self.assertEqual([], list(check_architecture.check_packages()))

    def test_duplicate_package_and_game_names_report_the_name(self):
        self.asm("AiNative.UnityCore", ["UniTask"], base="packages/com.ainative.unitycore/Runtime",
                 overrideReferences=True)
        self.asm("AiNative.UnityCore")
        self.assertIn("duplicate assembly AiNative.UnityCore", "\n".join(check_architecture.check_packages()))

    def test_guid_in_hosting_and_physics_import(self):
        import shutil
        game = self.root / "templates/singleplayer"
        shutil.copytree(self.source / "templates/singleplayer", game)
        project = "templates/features/physics/Runner/AiNative.Physics.targets"
        text = (self.source / project).read_text()
        self.write(project, text.replace("AiNative.Physics.Jolt", "AiNative.Server.Host"))
        self.assertIn("AiNative.Server.Host", "\n".join(check_architecture.check_projects()))
        self.write(project, text)
        asm = game / "Unity/Assets/Game/Hosting/Game.Hosting.asmdef"
        asm.write_text(asm.read_text().replace('"Game.Rules"', '"GUID:23c127ddade54ab49181519e94699a07"'))
        self.assertEqual([], list(check_architecture.check_projects()))


class PlayerIsolationTests(unittest.TestCase):
    def test_ordinary_player_does_not_parse_demo_acceptance_arguments(self):
        for project in ("AssetsDemo", "UIDemo", "GridGame", "PhysicsSandbox"):
            folder = check_architecture.ROOT / "examples/unity" / project / "Assets"
            for file in folder.rglob("*.cs"):
                if {"Editor", "Acceptance", "Tests", "PlayTests", "CycleTests"}.intersection(file.parts):
                    continue
                # Only the explicit positive branches exclude ordinary Players.
                guards = []
                for line in file.read_text(encoding="utf-8-sig").splitlines():
                    line = line.strip()
                    if line.startswith("#if "):
                        guards.append(line[4:].strip())
                    elif line.startswith(("#else", "#elif")):
                        guards[-1] = ""
                    elif line.startswith("#endif"):
                        guards.pop()
                    elif "GetCommandLineArgs(" in line:
                        with self.subTest(file=file.name, call=line):
                            self.assertTrue(any(set(v.strip() for v in g.split("||")) <=
                                                {"UNITY_EDITOR", "AINATIVE_ACCEPTANCE"} for g in guards))


class DistributionTests(unittest.TestCase):
    def test_all_generated_rules_compile_without_host_or_adapter(self):
        import shutil
        from game_template import configure_challenge, PRESETS
        source = check_architecture.ROOT / "templates"
        for preset in PRESETS:
            with self.subTest(template=preset), tempfile.TemporaryDirectory() as folder:
                root = Path(folder)
                shutil.copytree(source / "singleplayer", root, dirs_exist_ok=True)
                shutil.copytree(source / "challenge", root / "Framework/templates/challenge")
                configure_challenge(root, preset)
                self.assertEqual([], list(check_architecture.check_layers(root.resolve())))
                rules = root / "Unity/Assets/Game/Rules"
                text = "\n".join(p.read_text(encoding="utf-8") for p in rules.rglob("*.cs"))
                for forbidden in ("AiNative.Hosting", "Physics.Jolt", "System.Text.Json", "UnityEngine", "System.IO", "System.Net"):
                    self.assertNotIn(forbidden, text, f"{preset}: leaked {forbidden}")
                assembly = json.loads((rules / "Game.Rules.asmdef").read_bytes())
                self.assertTrue(assembly["noEngineReferences"])
                self.assertTrue(assembly["overrideReferences"])
                self.assertFalse(assembly.get("references"))
                dlls = {"AiNative.Core.dll"}
                if preset == "realtime-physics":
                    dlls.add("AiNative.Physics.dll")
                self.assertEqual(set(assembly["precompiledReferences"]), dlls)
                self.assertTrue((rules.parent / "Hosting/Game.Hosting.asmdef").is_file())
                self.assertTrue((root / "Hosting/Game.Hosting.csproj").is_file())
                self.assertIn("Game.Hosting.csproj", (root / "Runner/Runner.csproj").read_text(encoding="utf-8"))

    def test_template_projects_reject_host_jolt_and_unreviewed_friends(self):
        import shutil
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            for path in ["templates/singleplayer", "examples/AiNative.GridGame", "examples/AiNative.PhysicsSandbox",
                         "src/AiNative.Server.Rooms"]:
                shutil.copytree(check_architecture.ROOT / path, root / path, ignore=shutil.ignore_patterns("bin", "obj"))
            with patch.object(check_architecture, "ROOT", root):
                path = root / "templates/singleplayer/Rules/Game.Rules.csproj"
                for ref in ["Hosting", "Physics.Jolt", "Multiplayer.Protocol"]:
                    xml = f'<ProjectReference Include="../Framework/src/AiNative.{ref}/AiNative.{ref}.csproj" />'
                    path.write_text(f'<Project><ItemGroup>{xml}</ItemGroup></Project>')
                    self.assertTrue(any(ref in s for s in check_architecture.check_projects()), ref)
                path = root / "src/AiNative.Server.Rooms/AiNative.Server.Rooms.csproj"
                path.write_text('<Project><ItemGroup><InternalsVisibleTo Include="Other.Game"/></ItemGroup></Project>')
                self.assertTrue(any("Other.Game" in s for s in check_architecture.check_projects()))

    def test_multiplayer_requires_each_direct_binary_and_restricted_visibility(self):
        source = check_architecture.ROOT / "packages/com.ainative.unity.multiplayer/Runtime/AiNative.Unity.Multiplayer.asmdef"
        definition = json.loads(source.read_bytes())
        required = ("AiNative.Multiplayer.Protocol.dll", "Google.Protobuf.dll", "AiNative.Hosting.dll", "System.Text.Json.dll")
        self.assertTrue(definition.get("overrideReferences"))
        with tempfile.TemporaryDirectory() as folder, patch.object(check_architecture, "ROOT", Path(folder)):
            path = Path(folder) / "packages/com.ainative.unity.multiplayer/Runtime" / source.name
            path.parent.mkdir(parents=True)
            for ref in required:
                with self.subTest(ref=ref):
                    dlls = definition["precompiledReferences"].copy()
                    dlls.remove(ref)
                    path.write_text(json.dumps(dict(definition, precompiledReferences=dlls)))
                    self.assertTrue(any(ref in s for s in check_architecture.check_packages()))
            path.write_text(json.dumps(dict(definition, overrideReferences=False)))
            self.assertTrue(any("overrideReferences" in s for s in check_architecture.check_packages()))

    def test_examples_cannot_read_server_or_simulation_internals(self):
        for name in ("src/AiNative.Server.Rooms/AiNative.Server.Rooms.csproj",
                     "examples/AiNative.PhysicsSandbox/AiNative.PhysicsSandbox.csproj"):
            with self.subTest(project=name):
                path = check_architecture.ROOT / name
                friends = [i.get("Include") for i in check_architecture.ET.parse(path).iter("InternalsVisibleTo")]
                self.assertFalse([f for f in friends if not f.endswith(".Tests")])

    def test_unitycore_does_not_export_all_internals_to_examples(self):
        path = check_architecture.ROOT / "packages/com.ainative.unitycore/Runtime/AssemblyInfo.cs"
        text = path.read_text(encoding="utf-8")
        self.assertNotIn("Demo.", text)
        self.assertNotIn(".UI.PlayTests", text)
