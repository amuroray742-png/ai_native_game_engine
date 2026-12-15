"""Local checkpoints and three-way cell merges. Only explicit apply replaces workbooks."""
import argparse
import json
from pathlib import Path
import re
import sys

from game_files import atomic_write
from localization_editor import token
from localization_workbooks import compiler, fingerprints, transact


def describe(root, configuration='Release'):
    state = fingerprints(root)
    source = compiler(root, 'localize-inspect', configuration=configuration)
    settings = source['settings']
    original = settings['SourceLanguage'].replace('-', '_')
    fields = {code: code.replace('-', '_') for code in settings['Languages']}
    cells, metadata = {}, {}
    for row in source['rows']:
        data = row['Data']
        key = data['id']
        if row['role'] == 'Parameters':
            metadata.setdefault(key, []).append({k: data[k] for k in ('name', 'position', 'valueType', 'role')})
    for row in source['rows']:
        if row['role'] != 'Strings':
            continue
        data = row['Data']
        key = data['id']
        if key in cells:
            raise ValueError(f'Duplicate text key {key}')
        signature = sorted(metadata.get(key, []), key=lambda arg: arg['position'])
        cells[key] = dict(table=row['table'], source=token([data[original], signature]),
                          originalLanguage=settings["SourceLanguage"], signature=token(signature),
                          values={code: data[field] or '' for code, field in fields.items()})
    if fingerprints(root) != state:
        raise ValueError('Source changed while reading')
    return state, cells


def checkpoint(current, changes=None):
    if changes is None:
        changes = [dict(id=key, language=language, value=value) for key, cell in current.items()
                   for language, value in cell['values'].items()]
    seen, result = set(), []
    for item in changes:
        key, language = item['id'], item['language']
        if (key, language) in seen or not isinstance(item['value'], str):
            raise ValueError('Repeated or invalid edit')
        seen.add((key, language))
        original = current[key]
        result.append(dict(id=key, language=language, value=item['value'],
                           base=original['values'][language], source=original['source'],
                           signature=original['signature']))
    return result


def merge(current, items, restore=False):
    conflicts, changes, edits = [], [], {}
    for item in items:
        key, language = item['id'], item['language']
        row = current.get(key)
        latest = row['values'].get(language) if row else None
        if latest == item['value']:
            continue
        reason = None
        if latest is None:
            reason = 'Removed'
        elif row['source'] != item['source'] and not (
                restore and language == row['originalLanguage'] and row['signature'] == item.get('signature')):
            reason = 'SourceChanged'
        elif latest != item['base']:
            reason = 'CellChanged'
        if reason and (not restore or reason != 'CellChanged'):
            conflicts.append(dict(item, latest=latest, reason=reason))
            continue
        changes.append(dict(item, latest=latest))
        edit = edits.setdefault(key, dict(table=row['table'], key=[key], values={}))
        edit['values'][language.replace('-', '_')] = item['value'] or None
    return list(edits.values()), changes, conflicts


def execute(root, cache, request, configuration='Release'):
    if cache.resolve().is_relative_to(root.resolve()):
        raise ValueError('Keep checkpoints outside the source directory')
    cache = cache / token(str(root.resolve()))[:24]
    operation = request['op']
    if operation == 'list':
        return dict(ok=True, names=sorted(f.stem for f in cache.glob('*.json')))
    name = request.get('name', 'current')
    if not re.fullmatch(r'[\w-]{1,80}', name):
        raise ValueError('Invalid checkpoint name')
    path = cache / (name + '.json')
    state, current = describe(root, configuration)
    if operation in ('save', 'checkpoint'):
        if path.exists():
            raise ValueError('Use a new name')
        if request.get('revision') and request['revision'] != token(state):
            raise ValueError('Refresh the Excel sources before saving a draft')
        items = checkpoint(current, None if operation == 'checkpoint' else request['changes'])
        if operation == 'save':
            items = [item for item in items if item['base'] != item['value']]
        atomic_write(path, json.dumps(dict(items=items, history=operation == 'checkpoint')).encode())
        return dict(ok=True, name=name, count=len(items))
    if operation not in ('diff', 'apply', 'trial'):
        raise ValueError('Unknown operation')
    document = json.loads(path.read_bytes())
    items = document['items']
    selected = request.get('selected')
    if request.get('restoreKey') and request.get('restoreLanguage'):
        selected = [[request['restoreKey'], request['restoreLanguage']]]
    if document['history'] and operation in ('apply', 'diff') and not selected:
        raise ValueError('Choose the cells to restore explicitly')
    if selected is not None:
        items = [p for p in items if [p['id'], p['language']] in selected]
    edits, changes, conflicts = merge(current, items, document['history'] and bool(selected))
    revision = token([state, changes, conflicts])
    if operation == 'apply' and request.get('revision') != revision:
        raise ValueError('Review the latest diff first')
    report = dict(ok=True, conflicts=conflicts, changes=changes, revision=revision, written=[])
    if operation == 'trial':
        def preview(folder):
            output = folder.parent / 'compiled'
            compiler(folder, 'localize', '--strict', '--out', output, configuration=configuration)
            report['catalog'] = (output / 'Localization.json').read_text(encoding='utf-8')
        checked = transact(root, edits, preview=preview, configuration=configuration)
        if checked['before'] != state or fingerprints(root) != state:
            raise ValueError('Source changed while preparing trial')
    elif edits:
        checked = transact(root, edits, expected=state if operation == 'apply' else None, configuration=configuration)
        if checked['before'] != state:
            raise ValueError('Source changed while preparing trial')
        report['written'] = checked['written']
    return report


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', required=True, type=Path)
    parser.add_argument('--cache', required=True, type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(execute(args.root, args.cache, json.load(sys.stdin.buffer))))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
