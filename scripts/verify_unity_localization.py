"""Verify localization in an isolated Mac or Windows Unity editor."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import tarfile

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT, check_log, read_test_report, read_unity_version, write_json


def tmp_essentials(project):
    # Use the installed uGUI package in the isolated copy only. Retain Unity GUIDs.
    packages = project / 'Library/PackageCache'
    archive, = packages.glob('com.unity.ugui@*/Package Resources/TMP Essential Resources.unitypackage')
    with tarfile.open(archive) as source:
        entries = {item.name: item for item in source if item.isfile()}
        for name, item in entries.items():
            if not name.endswith('/pathname'):
                continue
            relative = source.extractfile(item).read().decode('utf-8').strip()
            target = (project / relative).resolve()
            if not target.is_relative_to(project / 'Assets/TextMesh Pro'):
                raise ValueError(f'Unexpected TMP resource {relative}')
            target.parent.mkdir(parents=True, exist_ok=True)
            prefix = name.removesuffix('pathname')
            for extension in ('', '.meta'):
                part = entries.get(prefix + 'asset' + extension)
                if part:
                    Path(str(target) + extension).write_bytes(source.extractfile(part).read())


def verify(output, benchmark=False):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / 'examples/unity/AssetsDemo', workspace)
    manifest = project / 'Packages/manifest.json'
    data = json.loads(manifest.read_bytes())
    packages = ['com.ainative.unity.localization', 'com.ainative.unitycore.localization.assets',
                'com.ainative.unitycore.input', 'com.ainative.unitycore.input.ui', 'com.ainative.unity.localization.tmp',
                'com.ainative.unity.localization.toolkit', 'com.ainative.unity.localization.input']
    for name in packages:
        shutil.copytree(ROOT / 'packages' / name, workspace / 'packages' / name)
        data['dependencies'][name] = 'file:../../../../packages/' + name
    data['testables'] = packages[:2]
    write_json(manifest, data)
    for name in ['AiNative.Localization', 'AiNative.Input']:
        subprocess.run(['dotnet', 'build', 'src/' + name, '-c', 'Release', '-p:RestoreLockedMode=true'],
                       cwd=ROOT, check=True)
        shutil.copyfile(ROOT / 'src' / name / 'bin/Release/netstandard2.1' / (name + '.dll'),
                        project / 'Assets' / (name + '.dll'))
    resources = project / 'Assets/Resources'
    resources.mkdir(exist_ok=True)
    write_json(resources / 'AiNativeInput.json', dict(SchemaVersion=1,
        Actions=[dict(Id='jump', Symbol='Jump', Kind='Button', Context='Gameplay')],
        Bindings=[dict(ActionId='jump', BindingId='jump.key', Device='Keyboard', Control='Space'),
                  dict(ActionId='jump', BindingId='jump.pad', Device='Gamepad', Control='ButtonSouth')]))
    labels = project / 'Assets/LabelTests'
    labels.mkdir()
    shutil.copyfile(ROOT / 'scripts/unity/LocalizationBindingTests.cs', labels / 'BindingTests.cs')
    write_json(labels / 'LabelTests.asmdef', dict(name='LabelTests', overrideReferences=True,
        precompiledReferences=['AiNative.Localization.dll', 'AiNative.Input.dll', 'nunit.framework.dll'],
        optionalUnityReferences=['TestAssemblies'], references=['AiNative.Unity.Localization',
        'AiNative.Unity.Localization.TMP', 'AiNative.Unity.Localization.Input', 'AiNative.Unity.Localization.Toolkit',
        'AiNative.UnityCore.Input.UI', 'AiNative.Unity.Input', 'UnityEngine.UI', 'Unity.TextMeshPro', 'Unity.InputSystem']))
    version = (project / 'ProjectSettings/ProjectVersion.txt').read_text().splitlines()[0].split()[1]
    inventory = json.loads(subprocess.check_output(['unity', 'editors', '--installed', '--format', 'json']))
    editor = Path(next(item['location'] for item in inventory['data']['items'] if item['version'] == version))
    if editor.suffix == '.app':
        editor = editor / 'Contents/MacOS/Unity'
    # Inject editor-only probes into the isolated host. No test assets enter a production build.
    probe = project / 'Assets/LocTests'
    probe.mkdir()
    shutil.copyfile(ROOT / 'scripts/unity/LocalizationIntegrationTests.cs', probe / 'IntegrationTests.cs')
    write_json(probe / 'LocalizationAcceptance.asmdef', dict(
        name='LocalizationAcceptance', overrideReferences=True,
        precompiledReferences=['AiNative.Localization.dll', 'nunit.framework.dll'], includePlatforms=['Editor'], optionalUnityReferences=['TestAssemblies'],
        references=['AiNative.Unity.Localization', 'AiNative.Unity.Localization.Editor', 'AiNative.UnityCore',
                    'AiNative.UnityCore.Assets', 'AiNative.UnityCore.Assets.Editor', 'AiNative.UnityCore.Localization.Assets',
                    'UnityEngine.UI', 'UniTask']))
    write_json(project / 'Assets/LocProbe.json', dict(FormatVersion=2, Languages=['zh-CN', 'en'], Rows=[
        dict(Key='StartupRetry', Values=['重试', 'Retry']),
        dict(Key='StartupFailure', Values=['{0} 错误 {1}', '{0} Error {1}']),
        dict(Key='StartupProgress', Values=['{0} 进度 {1}', '{0} Loading {1}'])]))
    # The Editor only sees this copy of the Excel sources and the prebuilt CLI.
    source = workspace / 'examples/config/AssetsDemo/Localization'
    shutil.copytree(ROOT / 'examples/config/GridGame/Localization', source)
    subprocess.run(['dotnet', 'build', 'src/AiNative.Config.Tool', '-c', 'Release', '-p:RestoreLockedMode=true'],
                   cwd=ROOT, check=True)
    location = Path('src/AiNative.Config.Tool/bin/Release/net10.0')
    shutil.copytree(ROOT / location, workspace / location)
    (workspace / 'scripts').mkdir()
    for script in ['localization.py', 'localization_editor.py', 'localization_workbooks.py',
                   'localization_agent.py', 'localization_quality.py', 'localization_tasks.py',
                   'localization_queue.py', 'localization_model.py', 'localization_reload.py',
                   'localization_trial.py', 'game_files.py']:
        shutil.copyfile(ROOT / 'scripts' / script, workspace / 'scripts' / script)
    from localization_workbooks import compiler
    edit = output / 'edit.json'
    write_json(edit, [dict(table='Strings', key=['Single'], values={'en': 'Reloaded'})])
    compiler(source, 'localize-copy', '--strict', '--changes', edit, '--out', workspace / 'Edited')
    if benchmark:
        import localization_benchmark
        localization_benchmark.prepare(workspace, source)
        shutil.copyfile(ROOT / 'scripts/unity/LocalizationPerformance.cs', probe / 'LocalizationPerformance.cs')
    log, xml = output / 'editor.log', output / 'editor.xml'
    fixture = 'LocalizationAcceptance.IntegrationTests'
    subprocess.run([editor, '-batchmode', '-projectPath', project, '-runTests', '-testPlatform', 'EditMode',
                    '-testFilter', fixture, '-testResults', xml, '-logFile', log], check=True, timeout=600)
    check_log(log)
    read_unity_version(log, version)
    editor_result = read_test_report(xml, fixture, minimum=5)
    if benchmark:
        write_json(output / 'performance.json', localization_benchmark.summary(log))
    tmp_essentials(project)
    settings = project / 'ProjectSettings/EditorSettings.asset'
    original = settings.read_text()
    results = []
    for mode, number in [('on', 0), ('off', 1)]:
        updated = re.sub(r'(?m)^  m_EnterPlayModeOptionsEnabled: \d+$', '  m_EnterPlayModeOptionsEnabled: 1', original)
        updated = re.sub(r'(?m)^  m_EnterPlayModeOptions: \d+$', f'  m_EnterPlayModeOptions: {number}', updated)
        settings.write_text(updated)
        log, xml = output / f'{mode}.log', output / f'{mode}.xml'
        fixture = 'AiNative.Unity.Localization.Tests'
        subprocess.run([editor, '-batchmode', '-projectPath', project, '-runTests', '-testPlatform', 'PlayMode',
                        '-testFilter', fixture, '-testResults', xml, '-logFile', log], check=True, timeout=600)
        check_log(log)
        read_unity_version(log, version)
        results.append(read_test_report(xml, fixture, minimum=8))
    if results[0]['tests'] != results[1]['tests']:
        raise ValueError('Different tests across Domain Reload modes')
    write_json(output / 'summary.json', dict(version=version, editor=editor_result, results=results))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--benchmark', action='store_true')
    args = parser.parse_args()
    verify(args.output.resolve(), args.benchmark)
