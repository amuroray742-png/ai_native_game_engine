"""Mac Unity visual probe. Third-party shaping code stays in the disposable checkout."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tarfile

from unity_packages import copy_verification_project, verification_workspace
from unity_verification import ROOT, check_log, read_test_report, read_unity_version, write_json
from verify_unity_localization import tmp_essentials

REVISION = 'f480419bbbffed1be3c129d68cc0182afcfbcac3'
ARCHIVE_SHA256 = 'cdf7679a633df27c64e0b6466a02af3d6141353fac831ee5d71680e3d077ab53'


def install(archive, destination):
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    if digest != ARCHIVE_SHA256:
        raise ValueError(f'Unexpected RTLTMPro archive {digest}')
    total = 0
    with tarfile.open(archive) as package:
        for member in package:
            if not member.isfile():
                continue
            path = Path(member.name).relative_to(Path(member.name).parts[0])
            prefix = Path('Assets/RTLTMPro/Scripts/Runtime')
            if path == Path('LICENSE'):
                relative = Path('LICENSE.txt')
            elif path.is_relative_to(prefix) and path.suffix in ('.cs', '.asmdef'):
                relative = path.relative_to(prefix)
            else:
                continue
            if '..' in relative.parts:
                raise ValueError(relative)
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(package.extractfile(member).read())
            total += member.size
    return total


def verify(output, archive, baseline=None):
    output.mkdir(parents=True, exist_ok=False)
    workspace = verification_workspace(output)
    project = copy_verification_project(ROOT / 'examples/unity/AssetsDemo', workspace)
    manifest = project / 'Packages/manifest.json'
    data = json.loads(manifest.read_bytes())
    for suffix in ['', '.toolkit', '.tmp']:
        name = 'com.ainative.unity.localization' + suffix
        shutil.copytree(ROOT / 'packages' / name, workspace / 'packages' / name)
        data['dependencies'][name] = 'file:../../../../packages/' + name
    write_json(manifest, data)
    subprocess.run(['dotnet', 'build', 'src/AiNative.Localization', '-c', 'Release', '-p:RestoreLockedMode=true'],
                   cwd=ROOT, check=True)
    shutil.copyfile(ROOT / 'src/AiNative.Localization/bin/Release/netstandard2.1/AiNative.Localization.dll',
                    project / 'Assets/AiNative.Localization.dll')
    size = install(archive, project / 'Assets/ProbeRTL')
    test = project / 'Assets/LocalizationDemo'
    test.mkdir()
    shutil.copyfile(ROOT / 'examples/unity/LocalizationDemo/LocalizationDemo.cs', test / 'LocalizationDemo.cs')
    write_json(test / 'DemoTests.asmdef', dict(name='DemoTests', overrideReferences=True,
        precompiledReferences=['AiNative.Localization.dll', 'nunit.framework.dll'],
        optionalUnityReferences=['TestAssemblies'], references=['AiNative.Unity.Localization',
        'AiNative.Unity.Localization.Toolkit', 'Unity.TextMeshPro', 'UnityEngine.UI', 'RTLTMPro']))
    # The 6000.3 setting is editor-internal. This helper is injected into the isolated editor only.
    helper = project / 'Assets/LocSetup'
    helper.mkdir()
    write_json(helper / 'Setup.asmdef', dict(name='LocSetup', includePlatforms=['Editor']))
    (helper / 'Setup.cs').write_text('''using System;
using System.Reflection;
public static class LocSetup
{
    public static void Enable()
    {
        var type = Type.GetType("UnityEditor.UIElements.UIToolkitProjectSettings, UnityEditor.UIElementsModule", true);
        var setting = type.GetProperty("enableAdvancedText", BindingFlags.NonPublic | BindingFlags.Static);
        setting.SetValue(null, true);
        if (!(bool)setting.GetValue(null)) { throw new InvalidOperationException("ATG disabled"); }
    }
}
''', encoding='utf-8')
    version = (project / 'ProjectSettings/ProjectVersion.txt').read_text().splitlines()[0].split()[1]
    inventory = json.loads(subprocess.check_output(['unity', 'editors', '--installed', '--format', 'json']))
    editor = Path(next(item['location'] for item in inventory['data']['items'] if item['version'] == version))
    if editor.suffix == '.app':
        editor = editor / 'Contents/MacOS/Unity'
    command = [editor, '-batchmode', '-projectPath', project]
    setup = output / 'setup.log'
    subprocess.run([*command, '-executeMethod', 'LocSetup.Enable', '-quit', '-logFile', setup], check=True, timeout=600)
    check_log(setup)
    tmp_essentials(project)
    log, xml = output / 'screen.log', output / 'screen.xml'
    fixture = 'LocalizationDemo.Languages'
    subprocess.run([*command, '-runTests', '-testPlatform', 'PlayMode', '-testFilter', fixture,
                    '-localizationOutput', output, '-testResults', xml, '-logFile', log], check=True, timeout=600)
    check_log(log)
    read_unity_version(log, version)
    result = read_test_report(xml, fixture, minimum=3)
    rows = [json.loads(line[7:]) for line in log.read_text(encoding='utf-8', errors='replace').splitlines()
            if line.startswith('LOC_UI ')]
    if len(rows) != 30:
        raise ValueError('Incomplete screen report')
    images = []
    for prefix in ('', '1280x720'):
        for language in ('zh-CN', 'en', 'ar', 'pseudo', 'restored'):
            name = Path(prefix) / (language + '.png')
            proof = hashlib.sha256((output / name).read_bytes()).hexdigest()
            reference = baseline / name if baseline else None
            previous = hashlib.sha256(reference.read_bytes()).hexdigest() if reference and reference.exists() else None
            images.append(dict(file=name.as_posix(), sha256=proof, comparison='new' if not previous else
                               'same' if proof == previous else 'human review'))
    write_json(output / 'summary.json', dict(version=version, tests=result, rtlRevision=REVISION, rtlSourceBytes=size,
                                            controls=rows, screenshots=images))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--archive', type=Path, required=True)
    parser.add_argument('--baseline', type=Path)
    args = parser.parse_args()
    verify(args.output.resolve(), args.archive.resolve(), args.baseline)
