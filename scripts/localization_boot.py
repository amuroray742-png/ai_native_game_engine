"""Select the built-in text closure from the same validated catalog as business content."""
import json
import re


def bootstrap(table, config, rows):
    for start in config.get('roots', []):
        visit_dependency(start, config.get('assets', {}), [], set())
    keys = set(config.get('keys', []))
    selected = {key: ['key'] for key in keys}
    for row in rows:
        if row['role'] != 'Strings':
            continue
        data = row['Data']
        book = row['cells']['id'].split('/')[0]
        for kind, name in [('books', book), ('modules', data.get('category'))]:
            if name in config.get(kind, []):
                selected.setdefault(data['id'], []).append(f'{kind}/{name}')
    for kind in ('books', 'modules'):
        for name in config.get(kind, []):
            if not any(f'{kind}/{name}' in reasons for reasons in selected.values()):
                raise ValueError(f'Empty bootstrap group {kind}/{name}')
    all_rows = {row['Key']: row for row in table['Rows']}
    included = set()

    def visit(key, path):
        if key in included:
            return
        chain = [*path, key]
        row = all_rows.get(key)
        if key in path or not row or any(not text.strip() for text in row['Values']):
            raise ValueError('Invalid built-in text dependency ' + ' -> '.join(chain))
        for value in [*row['Values'], *(v['Text'] for v in row['Variants'])]:
            for child in re.findall(r'(?<!\{)(?:\{\{)*\{@([A-Za-z0-9_]+)\}', value):
                selected.setdefault(child, []).append(' -> '.join(chain))
                visit(child, chain)
        included.add(key)

    for key in sorted(selected):
        visit(key, [])
    if not included:
        raise ValueError('Empty bootstrap')
    return dict(table, Rows=[r for r in table['Rows'] if r['Key'] in included]), selected


def visit_dependency(key, assets, path, visited):
    if key in visited:
        return
    node = assets.get(key)
    if not node or not node.get('builtIn'):
        raise ValueError('Missing built-in dependency ' + ' -> '.join([*path, key]))
    visited.add(key)
    for child in node.get('requires', []):
        visit_dependency(child, assets, [*path, key], visited)


def install_bootstrap(root, data, edits):
    manifest = root / 'bootstrap.json'
    if not manifest.exists():
        edits.write('Assets/Resources/AiNativeLocalization.json', data)
        return
    from localization_workbooks import compiler
    settings = json.loads(manifest.read_bytes())
    source = compiler(root, 'localize-inspect')
    boot, reasons = bootstrap(json.loads(data), settings, source['rows'])
    print(json.dumps(dict(builtIn=reasons)))
    edits.write('Assets/Resources/AiNativeLocalization.json', json.dumps(boot, ensure_ascii=False).encode())
    edits.write('Assets/Localization/AiNativeBusiness.json', data)
