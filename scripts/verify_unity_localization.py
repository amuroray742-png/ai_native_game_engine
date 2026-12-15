"""Verify localization in an isolated Mac or Windows Unity editor."""
import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT, check_log, read_test_report, read_unity_version, write_json


def verify(output):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / 'examples/unity/AssetsDemo', workspace)
    manifest = project / 'Packages/manifest.json'
    data = json.loads(manifest.read_bytes())
    packages = ['com.ainative.unity.localization', 'com.ainative.unitycore.localization']
    for name in packages:
        shutil.copytree(ROOT / 'packages' / name, workspace / 'packages' / name)
        data['dependencies'][name] = 'file:../../../../packages/' + name
    data['testables'] = packages
    write_json(manifest, data)
    for name in ['AiNative.Localization']:
        subprocess.run(['dotnet', 'build', 'src/' + name, '-c', 'Release', '-p:RestoreLockedMode=true'],
                       cwd=ROOT, check=True)
        shutil.copyfile(ROOT / 'src' / name / 'bin/Release/netstandard2.1' / (name + '.dll'),
                        project / 'Assets' / (name + '.dll'))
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
                    'AiNative.UnityCore.Assets', 'AiNative.UnityCore.Assets.Editor', 'AiNative.UnityCore.Localization',
                    'UniTask']))
    write_json(project / 'Assets/LocProbe.json', dict(FormatVersion=2, Languages=['zh-CN', 'en'], Rows=[
        dict(Key='StartupRetry', Values=['重试', 'Retry']),
        dict(Key='StartupFailure', Values=['{0} 错误 {1}', '{0} Error {1}']),
        dict(Key='StartupProgress', Values=['{0} 进度 {1}', '{0} Loading {1}'])]))
    log, xml = output / 'editor.log', output / 'editor.xml'
    fixture = 'LocalizationAcceptance.IntegrationTests'
    subprocess.run([editor, '-batchmode', '-projectPath', project, '-runTests', '-testPlatform', 'EditMode',
                    '-testFilter', fixture, '-testResults', xml, '-logFile', log], check=True, timeout=600)
    check_log(log)
    read_unity_version(log, version)
    editor_result = read_test_report(xml, fixture, minimum=2)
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
        results.append(read_test_report(xml, fixture, minimum=4))
    if results[0]['tests'] != results[1]['tests']:
        raise ValueError('Different tests across Domain Reload modes')
    write_json(output / 'summary.json', dict(version=version, editor=editor_result, results=results))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    verify(parser.parse_args().output.resolve())
