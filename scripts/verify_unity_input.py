"""Run virtual input through the real Input System and uGUI in an isolated AssetsDemo copy."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT, check_log, read_test_report, read_unity_version, write_json

PACKAGES = ('com.ainative.unity.input', 'com.ainative.unity.input.ui', 'com.ainative.unitycore.input')


def verify(output):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / 'examples/unity/AssetsDemo', workspace)
    manifest = project / 'Packages/manifest.json'
    data = json.loads(manifest.read_bytes())
    for name in PACKAGES:
        shutil.copytree(ROOT / 'packages' / name, workspace / 'packages' / name)
        data['dependencies'][name] = 'file:../../../../packages/' + name
    data['testables'] = [*PACKAGES, 'com.unity.inputsystem']
    manifest.write_text(json.dumps(data, indent=2))
    subprocess.run(['dotnet', 'build', 'src/AiNative.Input', '-c', 'Release', '-p:RestoreLockedMode=true'], cwd=ROOT, check=True)
    shutil.copyfile(ROOT / 'src/AiNative.Input/bin/Release/netstandard2.1/AiNative.Input.dll',
                    project / 'Assets/AiNative.Input.dll')
    version = (project / 'ProjectSettings/ProjectVersion.txt').read_text().splitlines()[0].split()[1]
    inventory = json.loads(subprocess.check_output(['unity', 'editors', '--installed', '--format', 'json']))
    editor = Path(next(item['location'] for item in inventory['data']['items'] if item['version'] == version))
    if editor.suffix == '.app':
        editor = editor / 'Contents/MacOS/Unity'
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
        result = read_test_report(xml, 'InputAcceptance.DeviceTests', minimum=6)
        results.append(result)
    write_json(output / 'summary.json', dict(editor=version, results=results))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    verify(parser.parse_args().output.resolve())
