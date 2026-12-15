"""Build a current Editor candidate without touching player files, DLLs or generated source."""
import argparse
import json
from pathlib import Path
import sys
import tempfile

from game_files import atomic_write
from localization_workbooks import compiler, fingerprints, transact


def build(root, previous=None, configuration='Release'):
    state = fingerprints(root)
    fixes, warnings = {}, []
    source, old = None, {}
    with tempfile.TemporaryDirectory() as tmp:
        def compile_candidate(folder):
            output = Path(tmp) / 'catalog'
            compiler(folder, 'localize', '--out', output, '--strict', configuration=configuration)
            return json.loads((output / 'Localization.json').read_bytes())
        while True:
            try:
                if not fixes:
                    candidate = compile_candidate(root)
                else:
                    compiled = []
                    transact(root, list(fixes.values()), strict=False, configuration=configuration,
                             preview=lambda folder: compiled.append(compile_candidate(folder)))
                    candidate = compiled[0]
                break
            except ValueError as error:
                if not previous or len(warnings) >= 64:
                    raise
                problem = json.loads(str(error))
                if problem['code'] not in ('MissingTranslation', 'InvalidTranslation'):
                    raise
                if source is None:
                    source = compiler(root, 'localize-inspect', configuration=configuration)
                    if previous['Languages'] != source['settings']['Languages']:
                        raise
                    old = {r['Key']: r['Values'] for r in previous['Rows']}
                address = problem['path']
                found = [(row, name) for row in source['rows'] if row['role'] == 'Strings'
                         for name, cell in row['cells'].items() if cell == address]
                if not found or address in warnings:
                    raise
                row, field = found[0]
                key = row['Data']['id']
                if key not in old or field.replace('_', '-') not in previous['Languages']:
                    raise
                index = previous['Languages'].index(field.replace('_', '-'))
                edit = fixes.setdefault(key, dict(table=row['table'], key=[key], values={}))
                edit['values'][field] = old[key][index]
                warnings.append(address)
        if state != fingerprints(root):
            raise ValueError('Workbooks changed while compiling')
        return dict(ok=True, catalog=json.dumps(candidate, ensure_ascii=False), warnings=warnings)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path)
    parser.add_argument('--notify', type=Path, help='Unity project to notify, only while its Editor is running')
    args = parser.parse_args()
    try:
        if args.notify:
            if not (args.notify / 'Library').is_dir():
                raise ValueError('Expected Unity Editor workspace')
            atomic_write(args.notify / 'Library/AiNativeLocalization.refresh', b'refresh')
            print(json.dumps(dict(ok=True)))
        else:
            text = sys.stdin.buffer.read()
            print(json.dumps(build(args.root, json.loads(text) if text else None)))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
