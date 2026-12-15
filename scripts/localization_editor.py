"""Shared localization editor backend. Requests and replies are JSON, even on validation errors."""
from collections import defaultdict
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import tempfile

from localization_workbooks import compiler, fingerprints, transact


def token(data):
    return hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()


def references(project):
    refs = defaultdict(set)
    if not project:
        return refs
    for path in (project / 'Assets').rglob('*'):
        if path.suffix not in {'.cs', '.unity', '.prefab', '.uxml'} or path.name.endswith('.g.cs'):
            continue
        for line, text in enumerate(path.read_text(encoding='utf-8-sig', errors='replace').splitlines(), 1):
            for match in re.finditer(r'(?:TextKeys\.|\bKey:\s*|(?:Format\(|\.Set\(|TextReference\(|\[)"|localization-key=")([A-Z]\w*)', text):
                refs[match[1]].add(f'{path.relative_to(project).as_posix()}#{line}')
    return refs


def snapshot(root, project=None, configuration='Release'):
    before = fingerprints(root)
    source = compiler(root, 'localize-inspect', configuration=configuration)
    if before != fingerprints(root):
        raise ValueError('Source changed during inspection')
    schema = json.loads((root / 'schema.json').read_bytes())
    roles = source['settings']['Roles']
    books = [table['name'] for table in schema['tables'] if roles[table['name']] == 'Strings']
    languages = source['settings']['Languages']
    fields = [code.replace('-', '_') for code in languages]
    refs = references(project)
    strings = {}
    parameters = defaultdict(list)
    for row in source['rows']:
        if row['role'] == 'Parameters':
            parameters[row['Data']['id']].append(row['Data'])
    for row in source['rows']:
        data = row['Data']
        key = data['id']
        for field in fields if row['role'] == 'Strings' else ['text']:
            for child in re.findall(r'(?<!\{)\{@([A-Z]\w*)\}', data.get(field) or ''):
                refs[child].add(f'{key} {row["cells"][field]}')
        if row['role'] != 'Strings':
            continue
        if key in strings:
            raise ValueError('Duplicate key ' + key)
        strings[key] = row
    rows = []
    for key, row in sorted(strings.items()):
        data = row['Data']
        values = [data.get(field) or '' for field in fields]
        names = sorted(set(re.findall(r'(?<!\{)\{([a-zA-Z]\w*)(?=[:}])', '\n'.join(values))))
        declared = [x['name'] + ' ' + x['valueType'] for x in sorted(parameters[key], key=lambda p: p['position'])]
        rows.append(dict(id=key, table=row['table'], words=values, cells=[row['cells'][f] for f in fields],
                         category=data.get('category') or '', usage=data.get('usage') or '', refs=sorted(refs[key]),
                         parameters=declared or [name + (' int' if name.lower() in ('count', 'number', 'score') else ' string')
                                     for name in names]))
    report = dict(ok=True, revision=token(before), languages=languages, books=books, rows=rows,
                  source=source['settings']['SourceLanguage'], missingKeys=sorted(set(refs) - set(strings)))
    return report, strings


def handle(root, request, project=None, configuration='Release'):
    report, strings = snapshot(root, project, configuration)
    op = request.get('op', 'list')
    if op == 'list':
        with tempfile.TemporaryDirectory() as tmp:
            output = Path(tmp) / 'compiled'
            compiler(root, 'localize', '--out', output, configuration=configuration)
            report['catalog'] = (output / 'Localization.json').read_text(encoding='utf-8')
        if token(fingerprints(root)) != report['revision']:
            raise ValueError('Source changed while compiling the preview')
        return report
    if report['revision'] != request['revision']:
        raise ValueError('Source changed. Reload the table.')
    if op == 'apply':
        plan = json.loads(request['plan'])
        if token(plan['before']) != report['revision']:
            raise ValueError('Source changed. Refresh the diff.')
        fresh = handle(root, dict(op='preview', revision=report['revision'], rows=plan['rows']), project, configuration)
        if json.loads(fresh['plan']) != plan:
            raise ValueError('The preview is stale. Review the diff again.')
        result = transact(root, plan['changes'], expected=plan['before'], configuration=configuration)
        return dict(ok=True, written=result['written'], undo=plan['undo'], revision=token(fingerprints(root)))
    if op != 'preview':
        raise ValueError('Unknown operation')
    fields = [code.replace('-', '_') for code in report['languages']]
    changes, diff, undo = [], [], []
    for item in request['rows']:
        key = item['id']
        previous = strings.get(key)
        if len(item['words']) != len(fields):
            raise ValueError('Expected one translation for every column')
        words = dict(zip(fields, (word or None for word in item['words'])))
        if not previous:
            if item.get('delete') or item['table'] not in report['books']:
                raise ValueError(f'Invalid insert {key}')
            data = dict(id=key, **words, **json.loads(item.get('metadata') or '{}'))
            if data['id'] != key:
                raise ValueError('Invalid metadata')
            changes.append(dict(table=item['table'], op='insert', values=data))
            undo.append(dict(item, delete=True))
            diff.append(f'+ {key} {item["words"]}')
            continue
        old = previous['Data']
        prior = [old.get(f) or '' for f in fields]
        identity = dict(table=previous['table'], key=previous['key'])
        original = dict(id=key, table=previous['table'], words=prior)
        if item.get('delete'):
            usages = next(row['refs'] for row in report['rows'] if row['id'] == key)
            if usages:
                raise ValueError('Still referenced ' + ', '.join(usages))
            changes.append(dict(identity, op='delete'))
            original['metadata'] = json.dumps({k: v for k, v in old.items() if k != 'id' and k not in fields})
            diff.append(f'- {key} {prior}')
        else:
            updates = {name: value for name, value in words.items() if value != old[name]}
            if not updates:
                continue
            changes.append(dict(identity, values=updates))
            for name, value in updates.items():
                diff.append(f'{previous["cells"][name]} {key} {old[name]} → {value}')
        undo.append(original)
    if not changes:
        raise ValueError('No changes')
    result = transact(root, changes, configuration=configuration)
    if token(result['before']) != report['revision']:
        raise ValueError('Source changed. Refresh the diff.')
    return dict(ok=True, plan=json.dumps(dict(before=result['before'], changes=changes, undo=undo, rows=request['rows'])),
                diff='\n'.join(diff), revision=report['revision'])


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--project', type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(handle(args.root, json.load(sys.stdin.buffer), args.project)))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
