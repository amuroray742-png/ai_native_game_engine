"""Estimate, authorize, and run resumable translation jobs. No operation writes Excel."""
import argparse
import json
from pathlib import Path
import re
import sys

from game_files import atomic_write, exclusive
from localization_editor import token
from localization_model import chat, credential, estimate, integer, profile, prompt
from localization_quality import check
from localization_tasks import metadata, read
from localization_workbooks import digest, fingerprints

PROMPT_VERSION = 1


def persist(path, value):
    atomic_write(path, json.dumps(value, sort_keys=True, allow_nan=False).encode())


def selection(state, request):
    if request['mode'] == 'name':
        source = request['label']
        if not isinstance(source, str) or not source.strip() or len(source) > 512:
            raise ValueError('Select one static label')
        return [dict(id='', language='en', original=request['language'], source=source, task=token(source),
                     version=token(source), parameters=[], conditions=[], omit=[], base='', context={}, terms=[])]
    ids = request['tasks']
    if not ids or len(ids) != len(set(ids)):
        raise ValueError('Select distinct tasks')
    tasks = [state['tasks'][key] for key in ids]
    if any(t['locked'] for t in tasks):
        raise ValueError('A selected translation is locked')
    return tasks


def row(task, mode):
    item = {k: task[k] for k in ('task', 'id', 'language', 'version', 'base')}
    item.update(mode=mode, status='pending', text='', history=[], reason='', origin='Model', rounds=0, failures=0)
    if mode == 'translate' and task.get('memory'):
        item.update(status='ready', text=task['memory'], origin='Memory')
    return item


def verify(task, mode, text, used):
    if mode == 'name':
        if not re.fullmatch(r'[A-Z][A-Za-z0-9_]*', text) or text in used or text == 'TextKeys':
            return ['InvalidName']
        return []
    if mode == 'review':
        return []
    result = check(task, text)
    return result['errors'] + result['warnings']


def plan(root, request, configuration):
    if request.get('screenshots') or request.get('players') or request.get('accounts'):
        raise ValueError('Only selected static text can be sent')
    mode = request['mode']
    if mode not in ('translate', 'review', 'name'):
        raise ValueError('Unknown mode')
    state = read(root, configuration)
    model, external = profile(root, request['profile'])
    tasks = selection(state, request)
    items = [row(t, mode) for t in tasks]
    estimates = [estimate(model, prompt(t, mode, '', [])) for t, i in zip(tasks, items) if i['status'] == 'pending']
    known = None not in estimates
    limits = dict(maxCalls=integer(request['maxCalls'], 1, 10000), budget=integer(request.get('budget', 0)),
                  retries=integer(request.get('retries', 1), 0, 3), rounds=integer(request.get('rounds', 3), 1, 3))
    used = state['used'] if mode == 'name' else []
    scope = [prompt(t, mode, '', [])[1]['content'] for t, i in zip(tasks, items) if i['status'] == 'pending']
    identity = token([PROMPT_VERSION, used, state['game'], mode, model, external, limits, tasks, request.get('job', '')])
    report = dict(ok=True, revision=identity, game=state['game'], mode=mode, model=model['model'],
                  url=model['url'], external=external, limits=limits, planned=len(estimates), calls=0,
                  estimated=sum(estimates) if known else None, known=known, spent=0, unpriced=0,
                  scope=scope, status='estimated', items=items)
    return report, model, tasks, set(used)


def attempt(job, task, item, model, folder, save, adapter):
    previous = item['history'][-1] if item['history'] else {}
    messages = prompt(task, job['mode'], previous.get('text'), previous.get('issues'))
    if previous:
        messages[0]['content'] += ' Revision ' + str(item['rounds'])
    cache = folder / (token([model, messages]) + '.json')
    if cache.exists():
        return json.loads(cache.read_bytes())['text']
    limits = job['limits']
    reserve = estimate(model, messages)
    if job['calls'] >= limits['maxCalls'] or reserve is not None and reserve + job['spent'] > limits['budget']:
        job['status'] = 'budget'
        return None
    if adapter is chat:
        credential(model)
    job['calls'] += 1
    job['spent'] += reserve or 0
    item['status'] = 'sending'
    save()
    try:
        text, charge = adapter(model, messages)
    except Exception as error:
        item['reason'] = 'Timeout' if isinstance(error, TimeoutError) else 'InvalidResponseOrTransport'
        item['failures'] += 1
        item['status'] = 'failed' if item['failures'] > limits['retries'] else 'pending'
        return None
    if charge is None:
        job['unpriced'] += 1
    else:
        job['spent'] += charge - (reserve or 0)
    persist(cache, dict(text=text))
    return text


def run(job, tasks, used, model, directory, save, adapter, steps, unchanged, pause):
    job['status'] = 'running'
    for task, item in zip(tasks, job['items']):
        if item['status'] == 'sending':
            item.update(status='failed', reason='InterruptedCheckBilling')
        while item['status'] == 'pending':
            if not steps or pause.exists():
                job['status'] = 'paused'
                return
            unchanged()
            steps -= 1
            text = attempt(job, task, item, model, directory, save, adapter)
            if job['status'] == 'budget':
                return
            if text is not None:
                issues = verify(task, job['mode'], text, used)
                item['history'].append(dict(text=text, issues=issues))
                item.update(text=text, failures=0, reason=', '.join(issues), rounds=item['rounds'] + 1)
                if not issues:
                    item['status'] = 'ready'
                elif item['rounds'] >= job['limits']['rounds']:
                    item['status'] = 'failed'
                else:
                    item['status'] = 'pending'
            save()
    job['status'] = 'complete' if all(i['status'] == 'ready' for i in job['items']) else 'needsReview'


def execute(root, cache, request, configuration='Release', adapter=chat):
    if cache.resolve().is_relative_to(root.resolve()):
        raise ValueError('Use a private local cache outside the source directory')
    if request['op'] not in ('estimate', 'run', 'status', 'pause', 'resume'):
        raise ValueError('Unknown operation')
    settings = digest(root / 'models.json')
    snapshot = (fingerprints(root), metadata(root))
    report, model, tasks, used = plan(root, request, configuration)
    if request['op'] == 'estimate':
        return report
    if request.get('revision') != report['revision']:
        raise ValueError('Selection, profile or source changed. Estimate again.')
    folder = cache / token([str(root.resolve()), report['game']])
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / ('job-' + report['revision'] + '.json')

    pause = path.with_suffix('.pause')

    def save():
        persist(path, job)

    def load():
        if not path.exists():
            return report
        stored = json.loads(path.read_bytes())
        for key in ('revision', 'game', 'mode', 'model', 'url', 'external', 'limits', 'known', 'scope'):
            if stored[key] != report[key]:
                raise ValueError('Job does not match the authorized selection')
        integer(stored['calls'], 0, report['limits']['maxCalls'])
        integer(stored['spent'], 0, 10 ** 18)
        for old, new in zip(stored['items'], report['items'], strict=True):
            if new['origin'] == 'Memory' and old != new:
                raise ValueError('Memory-only tasks cannot be sent to a model')
            for key in ('task', 'id', 'mode', 'version', 'language', 'base', 'origin'):
                if old[key] != new[key]:
                    raise ValueError('Cached job has different tasks')
        return stored

    def unchanged():
        if settings != digest(root / 'models.json'):
            raise ValueError('Model policy changed')
        if snapshot != (fingerprints(root), metadata(root)):
            raise ValueError('Source or lock changed. Estimate again.')

    if request['op'] in ('pause', 'status'):
        if request['op'] == 'pause':
            pause.touch()
        job = load()
        if pause.exists() and job['status'] in ('estimated', 'running'):
            job['status'] = 'paused'
        return job
    with exclusive(folder / 'queue.lock'):
        if request.get('confirm') is not True or report['external'] and request.get('authorizeExternal') is not True:
            raise ValueError('Confirm the cost and permission to send the selected text')
        if not report['known'] and (request.get('allowUnpriced') is not True or report['limits']['budget']):
            raise ValueError('No price. Use an explicit call limit and acknowledge unknown cost without a money limit.')
        job = load()
        if request['op'] == 'resume':
            pause.unlink(missing_ok=True)
        elif pause.exists() or job['status'] == 'paused':
            if job['status'] in ('estimated', 'running'):
                job['status'] = 'paused'
            return job
        run(job, tasks, used, model, folder, save, adapter, integer(request.get('steps', 1), 1, 10000), unchanged, pause)
        save()
        return job


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--cache', type=Path, required=True)
    args = parser.parse_args()
    try:
        print(json.dumps(execute(args.root, args.cache, json.load(sys.stdin.buffer))))
    except Exception as error:
        print(json.dumps(dict(ok=False, error=str(error))))
        raise SystemExit(1)
