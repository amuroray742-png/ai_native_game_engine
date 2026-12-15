"""JSON translation tasks for local agents, the Unity window, and model-assisted review."""
import argparse
import json
from pathlib import Path
import sys

from localization_editor import token
from localization_tasks import read, metadata, memory_entry, reusable
from localization_quality import check
from localization_workbooks import compiler, transact


def select(state, request):
    for task in state['tasks'].values():
        if request.get('language') and task['language'] != request['language']:
            continue
        if request.get('ids') and task['id'] not in request['ids']:
            continue
        if request.get('tasks') and task['task'] not in request['tasks']:
            continue
        if request.get('missing') and task['base']:
            continue
        if request.get('pending') and reusable(task):
            continue
        yield task


def evaluate(task, item):
    text = item['text']
    if not isinstance(text, str) or not text.strip():
        raise ValueError('Candidates must contain text')
    reason = None
    if task['locked']:
        reason = 'Locked'
    elif item['version'] != task['version']:
        reason = 'SourceChanged'
    elif task['base'] not in (item['base'], text):
        reason = 'CellChanged'
    return dict(task=task['task'], id=task['id'], language=task['language'], location=task['location'],
                base=item['base'], current=task['base'], text=text, conflict=reason,
                quality=check(task, text), origin=item.get('origin', 'Agent'), reason=item.get('reason', ''))


def record(entries, task, action, text, origin, reason):
    key = task['task']
    previous = entries.get(key, {})
    if action in ('lock', 'unlock'):
        updated = dict(previous, locked=action == 'lock')
    else:
        updated = dict(previous, version=task['version'], value=text, origin=origin, review='approved')
    if previous == updated and text == task['base']:
        return False
    event = dict(action=action, version=task['version'], old=task['base'], text=text, origin=origin, reason=reason)
    updated['history'] = [*previous.get('history', []), event]
    entries[key] = updated
    return True


def prepare(state, request, report):
    entries = state['reviews']['entries']
    edits, seen, changed = {}, set(), False
    for item in request['items']:
        if item.get('mode', 'translate') != 'translate' or item.get('status', 'ready') != 'ready':
            raise ValueError('Only finished translation candidates enter approval')
        key = item['task']
        if key in seen:
            raise ValueError('Duplicate task')
        seen.add(key)
        task = state['tasks'].get(key)
        if task is None:
            report['conflicts'].append(dict(task=key, conflict='Removed'))
            continue
        action = item.get('action', 'approve')
        if action in ('lock', 'unlock'):
            if item['version'] != task['version'] or item['base'] != task['base']:
                raise ValueError('Refresh before changing locks')
            changed |= record(entries, task, action, task['base'], 'Reviewer', item.get('reason', ''))
            report['changes'].append(dict(task=key, id=task['id'], action=action))
            continue
        if action != 'approve':
            raise ValueError('Unknown reviewer action')
        result = evaluate(task, item)
        if result['conflict']:
            report['conflicts'].append(result)
            continue
        if result['quality']['errors']:
            report['invalid'].append(result)
            continue
        text = result['text']
        if text != task['base']:
            table, row, field = state['positions'][key]
            edit = edits.setdefault((table, token(row)), dict(table=table, key=row, values={}))
            edit['values'][field] = text
        changed |= record(entries, task, action, text, result['origin'], result['reason'])
        report['changes'].append(result)
    return list(edits.values()), changed


def review(root, state, request, configuration):
    applying = request['op'] == 'apply'
    if request.get('game') != state['game']:
        raise ValueError('Wrong game')
    report = dict(ok=True, game=state['game'], changes=[], conflicts=[], invalid=[], written=[])
    edits, changed = prepare(state, request, report)
    revision = token([state['game'], state['before'], state['extra'], request['items']])
    report['revision'] = revision
    if applying and (request.get('revision') != revision or request.get('confirm') is not True):
        raise ValueError('Review and confirm the latest diff first')

    def guard():
        if metadata(root) != state['extra']:
            raise ValueError('Translation metadata changed during approval')

    def preview(folder):
        if request['op'] == 'preview':
            output = folder.parent / 'preview'
            compiler(folder, 'localize', '--out', output, configuration=configuration)
            report['catalog'] = (output / 'Localization.json').read_text(encoding='utf-8')

    if edits or changed or request['op'] == 'preview':
        checked = transact(root, edits, expected=state['before'] if applying else None,
                           reviews=state['reviews'] if changed else None, strict=False, guard=guard,
                           configuration=configuration, preview=preview)
        if checked['before'] != state['before']:
            raise ValueError('Refresh the diff')
        report['written'] = checked['written']
    return report


def execute(root, request, configuration='Release', project=None):
    state = read(root, configuration, project)
    op = request['op']
    if op in ('diff', 'apply', 'preview', 'import'):
        return review(root, state, request, configuration)
    tasks = list(select(state, request))
    reply = dict(ok=True, game=state['game'])
    if op == 'history':
        return dict(reply, records={t['task']: state['reviews']['entries'].get(t['task'], {}) for t in tasks})
    if op == 'memory':
        return dict(reply, approved=[memory_entry(t) for t in tasks if reusable(t)])
    if op == 'check':
        return dict(reply, errors=[t for t in tasks if t['quality']['errors']],
                    warnings=[t for t in tasks if t['quality']['warnings']])
    if op not in ('query', 'export'):
        raise ValueError('Unknown operation')
    if op == 'export':
        tasks = [t for t in tasks if not t['locked']]
    return dict(reply, items=tasks, revision=token([state['before'], state['extra']]))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', required=True, type=Path)
    parser.add_argument('--project', type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(execute(args.root, json.load(sys.stdin.buffer), project=args.project)))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
