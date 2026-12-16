"""Verify the input package in an independent project and with UnityCore and uGUI."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT, check_log, read_test_report, read_unity_version, write_json

PACKAGES = ('com.ainative.unitycore.input', 'com.ainative.unitycore.input.ui')


def verify_standalone(output, project, editor, version):
    # 只共享已复制的输入包源码。独立工程没有框架的清单、注册表、锁文件或编译缓存。
    standalone = project.parent / 'StandaloneInput'
    for folder in ('Assets', 'Packages', 'ProjectSettings'):
        (standalone / folder).mkdir(parents=True)
    for name in ('ProjectVersion.txt', 'ProjectSettings.asset'):
        shutil.copyfile(project / 'ProjectSettings' / name, standalone / 'ProjectSettings' / name)
    write_json(standalone / 'Packages/manifest.json', {
        'dependencies': {'com.ainative.unitycore.input': 'file:../../../../packages/com.ainative.unitycore.input',
                         'com.unity.test-framework': '1.6.0'},
        'testables': ['com.unity.inputsystem']
    })
    assets = standalone / 'Assets'
    shutil.copyfile(project / 'Assets/AiNative.Input.dll', assets / 'AiNative.Input.dll')
    shutil.copyfile(ROOT / 'scripts/unity/InputStandaloneTests.cs', assets / 'InputStandaloneTests.cs')
    write_json(assets / 'StandaloneInput.Tests.asmdef', dict(
        name='StandaloneInput.Tests', optionalUnityReferences=['TestAssemblies'],
        references=['AiNative.Unity.Input', 'Unity.InputSystem', 'Unity.InputSystem.TestFramework'],
        overrideReferences=True, precompiledReferences=['AiNative.Input.dll', 'nunit.framework.dll']))
    log, xml = output / 'standalone.log', output / 'standalone.xml'
    fixture = 'InputAcceptance.InputStandaloneTests'
    subprocess.run([editor, '-batchmode', '-projectPath', standalone, '-runTests', '-testPlatform', 'PlayMode',
                    '-testFilter', fixture, '-testResults', xml, '-logFile', log], check=True, timeout=600)
    check_log(log)
    read_unity_version(log, version)
    locked = json.loads((standalone / 'Packages/packages-lock.json').read_bytes())['dependencies']
    if {'com.ainative.unitycore', 'com.cysharp.unitask', 'com.ainative.unitycore.input.ui'} & locked.keys():
        raise RuntimeError('Standalone input pulled in optional dependencies')
    if (standalone / 'Library/ScriptAssemblies/AiNative.UnityCore.Input.dll').exists():
        raise RuntimeError('UnityCore input adapter compiled without UnityCore')
    return read_test_report(xml, fixture)


def verify(output):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / 'examples/unity/AssetsDemo', workspace)
    manifest = project / 'Packages/manifest.json'
    data = json.loads(manifest.read_bytes())
    for name in PACKAGES:
        shutil.copytree(ROOT / 'packages' / name, workspace / 'packages' / name)
        data['dependencies'][name] = 'file:../../../../packages/' + name
    shutil.copyfile(ROOT / 'tests/AiNative.Input.Tests/InputStress.cs',
                    workspace / 'packages/com.ainative.unitycore.input.ui/Tests/InputStress.cs')
    # 测试入口只注入验证副本，正式 Editor 包不引用 NUnit，也不接触示例源工作簿。
    tools = workspace / 'packages/com.ainative.unitycore.input.ui/Editor'
    shutil.copyfile(ROOT / 'scripts/unity/InputEditorTests.cs', tools / 'InputEditorTests.cs')
    assembly, = tools.glob('*.asmdef')
    probe = json.loads(assembly.read_bytes())
    probe['optionalUnityReferences'] = ['TestAssemblies']
    probe['precompiledReferences'].append('nunit.framework.dll')
    assembly.write_text(json.dumps(probe))
    data['testables'] = [*PACKAGES, 'com.unity.inputsystem']
    manifest.write_text(json.dumps(data, indent=2))
    subprocess.run(['dotnet', 'build', 'src/AiNative.Input.Tool', '-c', 'Release', '-p:RestoreLockedMode=true'], cwd=ROOT, check=True)
    shutil.copyfile(ROOT / 'src/AiNative.Input/bin/Release/netstandard2.1/AiNative.Input.dll',
                    project / 'Assets/AiNative.Input.dll')
    version = (project / 'ProjectSettings/ProjectVersion.txt').read_text().splitlines()[0].split()[1]
    inventory = json.loads(subprocess.check_output(['unity', 'editors', '--installed', '--format', 'json']))
    editor = Path(next(item['location'] for item in inventory['data']['items'] if item['version'] == version))
    if editor.suffix == '.app':
        editor = editor / 'Contents/MacOS/Unity'
    standalone = verify_standalone(output, project, editor, version)
    source = project / 'TestInput'
    shutil.copytree(ROOT / 'examples/config/PhysicsSandbox/Input', source)
    subprocess.run(['dotnet', ROOT / 'src/AiNative.Input.Tool/bin/Release/net10.0/AiNative.Input.Tool.dll',
                    source, output / 'input'], cwd=ROOT, check=True)
    resources = project / 'Assets/Resources'
    resources.mkdir(exist_ok=True)
    shutil.copyfile(output / 'input/Input.json', resources / 'AiNativeInput.json')
    log, xml = output / 'editor.log', output / 'editor.xml'
    fixture = 'AiNative.UnityCore.Input.UI.Editor.InputEditorTests'
    subprocess.run([editor, '-batchmode', '-projectPath', project, '-runTests', '-testPlatform', 'EditMode',
                    '-testFilter', fixture, '-inputToolRoot', ROOT, '-testResults', xml, '-logFile', log],
                   check=True, timeout=600)
    check_log(log)
    read_unity_version(log, version)
    editor_tests = read_test_report(xml, fixture, minimum=2)
    results = []
    settings = project / 'ProjectSettings/EditorSettings.asset'
    original = settings.read_text()
    for mode, number in [('on', 0), ('off', 1)]:
        updated = re.sub(r'(?m)^  m_EnterPlayModeOptionsEnabled: \d+$', '  m_EnterPlayModeOptionsEnabled: 1', original)
        updated = re.sub(r'(?m)^  m_EnterPlayModeOptions: \d+$', f'  m_EnterPlayModeOptions: {number}', updated)
        settings.write_text(updated)
        log, xml = output / f'{mode}.log', output / f'{mode}.xml'
        # 只依赖 PlayerLoop 和 uGUI 射线，无需 Editor 设备发现或人工切换焦点。
        subprocess.run([editor, '-batchmode', '-projectPath', project, '-runTests', '-testPlatform', 'PlayMode', '-testFilter',
                        'InputAcceptance.DeviceTests', '-testResults', xml, '-logFile', log], check=True, timeout=600)
        check_log(log)
        read_unity_version(log, version)
        result = read_test_report(xml, 'InputAcceptance.DeviceTests', minimum=12)
        if 'InputAcceptance.DeviceTests.LifecycleIsRestartable' not in result['tests']:
            raise RuntimeError('Missing UnityCore input lifecycle test')
        measurements = re.findall(r'(?m)^InputStress .+$', log.read_text(encoding='utf-8', errors='replace'))
        if len(measurements) != 9 or 'InputAcceptance.DeviceTests.MeasureWarmInputWithAndWithoutDiagnostics' not in result['tests']:
            raise RuntimeError('Missing input measurements')
        result['measurements'] = measurements
        results.append(result)
    write_json(output / 'summary.json', dict(editor=version, standalone=standalone, editorTests=editor_tests, results=results))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    verify(parser.parse_args().output.resolve())
