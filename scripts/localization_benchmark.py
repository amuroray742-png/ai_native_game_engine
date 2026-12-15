"""Synthetic bilingual data for isolated Editor measurements, never written to the source project."""
from collections import defaultdict
import json
import math
import shutil
import zipfile

from localization_workbooks import compiler


def prepare(workspace, source):
    folder = workspace / 'Bench'
    folder.mkdir()
    for n in (10000, 50000, 100000):
        data = dict(Languages=['zh-CN', 'en'], Rows=[
            dict(Key='Key' + str(i), Values=[f'文案 {i}', f'Text {i}']) for i in range(n)])
        (folder / f'{n}.json').write_text(json.dumps(data, ensure_ascii=False), encoding='utf-8')
    # Use a six-header-row template and plain inline strings for all four snapshots.
    template = folder / 'template'
    compiler(source, 'template', '--out', template)
    with zipfile.ZipFile(template / 'Strings.xlsx') as book:
        parts = {p: book.read(p) for p in book.namelist()}
    for size in (0, 1, 10, 1000):
        rows = []
        for i in range(1000):
            values = [f'Bench{i}', f'标签 {i}', ('Changed ' if i < size else 'Label ') + str(i)]
            cells = ''.join(f'<x:c r="{letter}{1000+i}" t="inlineStr"><x:is><x:t>{value}</x:t></x:is></x:c>'
                            for letter, value in zip('ABC', values))
            rows.append(f'<x:row r="{1000+i}">{cells}</x:row>')
        name = str(size) if size else 'base'
        with zipfile.ZipFile(folder / f'{name}.xlsx', 'w', zipfile.ZIP_DEFLATED) as book:
            for path, raw in parts.items():
                if path.endswith('sheet1.xml'):
                    raw = raw.replace(b'</x:sheetData>', ''.join(rows).encode() + b'</x:sheetData>')
                book.writestr(path, raw)
    shutil.copyfile(source / 'schema.json', folder / 'schema.json')
    shutil.copyfile(folder / 'base.xlsx', folder / 'Strings.xlsx')
    compiler(folder, 'localize', '--strict', '--out', folder / 'compiled')


def summary(log):
    batches = defaultdict(list)
    for line in log.read_text(encoding='utf-8', errors='replace').splitlines():
        if line.startswith('LOC_METRIC '):
            item = json.loads(line[11:])
            batches[item['kind'] + str(item['size'])].append(item)
    expected = {'catalog10000', 'catalog50000', 'catalog100000', 'interaction0', 'updates1000',
                'excel1', 'excel10', 'excel1000'}
    if set(batches) != expected or any(len(rows) != 6 for rows in batches.values()):
        raise ValueError('Incomplete localization benchmark')
    results = {}
    for name, rows in batches.items():
        fields = {}
        for key in rows[0]:
            if key in ('kind', 'sample'):
                continue
            values = sorted(r[key] for r in rows[1:])
            fields[key] = dict(first=rows[0][key], max=values[-1], p95=values[math.ceil(.95 * len(values)) - 1])
        results[name] = dict(stats=fields, samples=rows)
    return results
