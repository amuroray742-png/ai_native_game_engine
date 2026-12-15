"""Exercise the macOS GridGame acceptance build in a disposable copy with its bundles initially missing."""
import argparse
import json
from pathlib import Path
import plistlib
import shutil
import subprocess
import time

from unity_verification import write_json


def audit(app):
    forbidden = {'reviews.json', 'memory.json', 'models.json', 'translation.json', 'ainative.config.tool.dll'}
    markers = [b'AINATIVE_LOCALIZATION_KEY_', b'localization_queue.py', b'localization_trial.py']
    files = 0
    for path in app.rglob('*'):
        if not path.is_file():
            continue
        if path.suffix.lower() in ('.py', '.xlsx') or path.name.lower() in forbidden:
            raise ValueError(f'Development file in player: {path}')
        files += 1
        with path.open('rb') as stream:
            previous = b''
            while data := stream.read(1024 * 1024):
                if any(marker in previous + data for marker in markers):
                    raise ValueError(f'Development reference in player: {path}')
                previous = data[-64:]
    return files


def verify(original, output):
    if output.is_relative_to(original) or original.suffix != '.app':
        raise ValueError('Use a separate output directory and a GridGame acceptance .app')
    output.mkdir(parents=True)
    files = audit(original)
    app = output / original.name
    shutil.copytree(original, app, symlinks=True)
    name = plistlib.loads((app / 'Contents/Info.plist').read_bytes())['CFBundleExecutable']
    player = (app / 'Contents/MacOS' / name).resolve(strict=True)
    assets, = app.rglob('StreamingAssets/AiNativeAssets')
    if not player.is_relative_to(app) or not assets.resolve().is_relative_to(app):
        raise ValueError('External links in player')
    hidden = output / 'missing'
    assets.rename(hidden)
    try:
        for stage in ('offline', 'restart'):
            path = output / (stage + '.json')
            args = [player, '-force-metal', '-screen-fullscreen', '0', '-screen-width', '900',
                    '-screen-height', '650', '-playerSmokeResult', path, '-languageProbe', stage,
                    '-logFile', output / (stage + '.log')]
            with subprocess.Popen(args) as proc:
                try:
                    if stage == 'offline':
                        deadline = time.monotonic() + 55
                        flag = Path(str(path) + '.waiting')
                        while not flag.exists() and time.monotonic() < deadline and proc.poll() is None:
                            time.sleep(.2)
                        if not flag.is_file():
                            raise RuntimeError('Offline startup did not reach the retry window')
                        hidden.rename(assets)
                        Path(str(path) + '.resume').touch()
                    if proc.wait(timeout=100) != 0 or not json.loads(path.read_bytes())['success']:
                        raise RuntimeError(f'Failed {stage}, see {output}')
                    if not path.with_suffix('.png').is_file():
                        raise RuntimeError(f'Missing screenshot for {stage}')
                finally:
                    if proc.poll() is None:
                        proc.kill()
    finally:
        if hidden.exists():
            hidden.rename(assets)
    write_json(output / 'summary.json', dict(app=str(original), checkedFiles=files,
                                             offline=True, retry=True, preferenceAfterRestart='en',
                                             switchedTo='zh-CN'))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    verify(args.app.resolve(), args.output.resolve())
