"""Stable per-game tasks. Excel positions are advisory and are resolved again before writing."""
from collections import defaultdict
from decimal import Decimal
import json
import re

from localization import ROOT
from localization_editor import references, token
from localization_quality import applicable, check, glossary
from localization_workbooks import compiler, digest, fingerprints


def metadata(root):
    terms = root / 'Terms'
    return dict(terms=fingerprints(terms) if terms.exists() else None,
                memory=digest(root / 'memory.json'), project=digest(root / 'translation.json'))


def conditions(data):
    tests = []
    for field, value in data.items():
        if value and re.fullmatch(r'parameter\d*', field):
            suffix = field[len('parameter'):]
            match, expected = data['match' + suffix], data['value' + suffix]
            if match == '指定数量':
                number = Decimal(expected)
                if not number.is_finite() or abs(number.adjusted()) > 28:
                    raise ValueError('Invalid exact condition')
                expected = format(number, 'f')
                if '.' in expected:
                    expected = expected.rstrip('0').rstrip('.')
                if not number:
                    expected = '0'
            tests.append([value, match, expected])
    return sorted(tests)


def cells(book):
    settings = book['settings']
    source = settings['SourceLanguage']
    variants, arguments, strings = {}, defaultdict(list), {}
    for row in book['rows']:
        data = row['Data']
        key = data['id']
        if row['role'] == 'Parameters':
            arguments[key].append({k: v for k, v in data.items() if k != 'id'})
        elif row['role'] == 'Variants':
            identity = (key, data['language'], token(conditions(data)))
            if identity in variants:
                raise ValueError(f'Duplicate condition at {key}')
            variants[identity] = row
        elif key in strings:
            raise ValueError(f'Duplicate key {key}')
        else:
            strings[key] = row

    for key, row in strings.items():
        data = row['Data']
        original = data[source.replace('-', '_')]
        for language in settings['Languages']:
            if language != source:
                yield row, language, language.replace('-', '_'), original, data, arguments[key]
    for (key, language, match), row in variants.items():
        if language != source:
            base = strings[key]['Data']
            other = variants.get((key, source, match))
            original = (other['Data']['text'] if other else None) or base[source.replace('-', '_')]
            yield row, language, 'text', original, base, arguments[key]


def read(root, configuration='Release', project=None):
    before = fingerprints(root)
    extra = metadata(root)
    if extra['project']:
        game = json.loads((root / 'translation.json').read_bytes())['game']
    elif root.resolve().parent.parent == (ROOT / 'examples/config').resolve():
        game = root.resolve().parent.name
    else:
        game = 'local-' + token(str(root.resolve()))
    if not game or not isinstance(game, str):
        raise ValueError('Set a game identifier in translation.json')
    reviews = (json.loads((root / 'reviews.json').read_bytes()) if before['reviews.json'] else
               dict(game=game, entries={}))
    if game != reviews['game']:
        raise ValueError('Review history belongs to another game')
    book = compiler(root, 'localize-inspect', configuration=configuration)
    source_language = book['settings']['SourceLanguage']
    terms = glossary(root, book['settings']['Languages'], configuration)
    refs = references(project)
    tasks, positions = {}, {}
    for row, language, field, source, base, params in cells(book):
        key = base['id']
        data = row['Data']
        tests = conditions(data) if row['role'] == 'Variants' else []
        identity = token([game, key, language, tests])
        if identity in tasks or not source:
            raise ValueError(f'Duplicate task or empty source {key}')
        context = {k: base[k] for k in ('module', 'category', 'usage', 'purpose', 'role', 'tone', 'context',
                                      'related', 'hierarchy', 'maxLength') if base.get(k)}
        matched = applicable(terms, source, language, context, key)
        omit = sorted(p.strip() for p in (data.get('omit') or '').split(',') if p.strip())
        omit = sorted(set(omit) | {name for name, match, _ in tests if match == '指定数量'})
        params = sorted(params, key=lambda p: p['position'])
        version = token([source_language, source, language, params, tests, omit, matched, context])
        current = data[field] or ''
        record = reviews['entries'].get(identity, {})
        stale = record.get('version', version) != version or record.get('value', current) != current
        task = dict(game=game, task=identity, id=key, language=language, original=source_language,
                    source=source, version=version, parameters=params, conditions=tests, omit=omit,
                    terms=matched, context=context, references=sorted(refs[key]), base=current,
                    location=row['cells'][field], snapshot=token(before),
                    locked=record.get('locked', False), stale=stale,
                    review=record.get('review', 'pending'), origin=record.get('origin', 'Excel'))
        task['quality'] = check(task, current)
        tasks[identity] = task
        positions[identity] = (row['table'], row['key'], field)

    approved = [memory_entry(t) for t in tasks.values() if reusable(t)]
    if extra['memory']:
        shared = json.loads((root / 'memory.json').read_bytes())
        if shared['game'] != game:
            raise ValueError('Import external memories explicitly into this game')
        approved.extend(shared['approved'])
    add_suggestions(tasks.values(), approved)
    if metadata(root) != extra or fingerprints(root) != before:
        raise ValueError('Sources changed during task export')
    used = sorted(r['Data']['id'] for r in book['rows'] if r['role'] == 'Strings')
    return dict(game=game, used=used, before=before, extra=extra, reviews=reviews, tasks=tasks, positions=positions)


def reusable(t):
    return t['review'] == 'approved' and not t['stale'] and not t['quality']['errors']


def memory_entry(t):
    return {k: t[k] for k in ('game', 'task', 'version', 'source', 'language', 'base', 'original')}


def add_suggestions(tasks, entries):
    by_source, similar = defaultdict(list), defaultdict(list)
    for entry in entries:
        by_source[entry['source'], entry['language'], entry['original']].append(entry)
        similar[entry['source'][:2], entry['language'], entry['original']].append(entry)
    for task in tasks:
        lang = (task['language'], task['original'])
        exact, hints = set(), set()
        for e in by_source[(task['source'], *lang)]:
            if e['task'] == task['task']:
                continue
            if e['version'] == task['version'] and not check(task, e['base'])['errors']:
                exact.add(e['base'])
            else:
                hints.add(e['base'])
        for e in similar[(task['source'][:2], *lang)][:5]:
            if e['source'] != task['source']:
                hints.add(e['base'])
        task['memory'] = next(iter(exact)) if len(exact) == 1 else None
        task['hints'] = sorted(hints | (exact if len(exact) > 1 else set()))[:5]
