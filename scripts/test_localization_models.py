"""Isolated fake services, no account or external network required."""
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import shutil
import tempfile
import threading
import unittest
from unittest.mock import patch

from localization import ROOT
from localization_agent import execute as agent
from localization_queue import execute
from localization_workbooks import fingerprints


class ModelTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.source = Path(temp.name) / 'Game/Localization'
        self.cache = Path(temp.name) / 'Cache'
        shutil.copytree(ROOT / 'examples/config/GridGame/Localization', self.source)
        self.settings = dict(url='http://127.0.0.1:1234/v1/chat/completions', model='fake',
                             maxOutput=64, inputRate=1000, outputRate=2000)
        self.configure()
        query = agent(self.source, dict(op='export', ids=['Single', 'Turn']), 'Debug')
        self.tasks = {t['id']: t for t in query['items']}
        self.request = dict(profile='dev', mode='translate', maxCalls=12, budget=50000,
                            tasks=[self.tasks['Single']['task']], confirm=True, steps=20)

    def configure(self, allow=False):
        (self.source / 'models.json').write_text(json.dumps(
            dict(allowExternal=allow, profiles=dict(dev=self.settings))), encoding='utf-8')

    def call(self, op, **args):
        return execute(self.source, self.cache, dict(self.request, op=op), 'Debug', **args)

    def estimate(self):
        report = self.call('estimate')
        self.request['revision'] = report['revision']
        return report

    def test_real_loopback_transport_invalid_response_cache_and_review(self):
        records = []

        class Endpoint(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_POST(self):
                records.append(json.loads(self.rfile.read(int(self.headers['Content-Length']))))
                self.send_response(200)
                self.end_headers()
                if len(records) == 1:
                    self.wfile.write(b'not-json')
                    return
                content = json.dumps(dict(text='Solo'))
                self.wfile.write(json.dumps(dict(choices=[dict(message=dict(content=content))],
                                                 usage=dict(prompt_tokens=20, completion_tokens=10))).encode())

        server = HTTPServer(('127.0.0.1', 0), Endpoint)
        self.addCleanup(server.server_close)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.shutdown)
        variable = 'AINATIVE_LOCALIZATION_KEY_TEST'
        self.settings.update(keyEnv=variable, url=f'http://127.0.0.1:{server.server_port}/v1/chat/completions')
        self.configure()
        before = fingerprints(self.source)
        price = self.estimate()['estimated']
        with patch.dict(os.environ, {variable: 'fake-credential-never-store'}):
            result = self.call('run')
            self.assertEqual(price + 40, result['spent'])
            self.assertEqual('complete', result['status'])
            self.assertEqual(2, self.call('resume')['calls'])
            self.request.update(job='new')
            self.estimate()
            self.assertEqual(0, self.call('run')['calls'])
        self.assertEqual(2, len(records))
        for request in records:
            content = json.loads(request['messages'][1]['content'])
            self.assertEqual({'conditions', 'context', 'id', 'language', 'omit', 'original', 'parameters',
                              'source', 'terms'}, set(content))
        self.assertNotIn('fake-credential-never-store', str(result))
        for path in self.cache.rglob('*.json'):
            self.assertNotIn(b'fake-credential-never-store', path.read_bytes())
        self.assertEqual(before, fingerprints(self.source))
        proposal = dict(op='diff', game=result['game'], items=result['items'])
        diff = agent(self.source, proposal, 'Debug')
        saved = agent(self.source, dict(proposal, op='apply', revision=diff['revision'], confirm=True), 'Debug')
        self.assertIn('Strings.xlsx', saved['written'])

    def test_limits_and_unpriced_budget(self):
        def unreachable(*_):
            raise AssertionError('No network expected')

        self.request['budget'] = 1
        self.estimate()
        result = self.call('run', adapter=unreachable)
        self.assertEqual('budget', result['status'])
        self.assertEqual(0, result['calls'])
        del self.settings['inputRate'], self.settings['outputRate']
        self.configure()
        self.request.update(budget=0, maxCalls=1)
        self.assertFalse(self.estimate()['known'])
        with self.assertRaisesRegex(ValueError, 'No price'):
            self.call('run', adapter=unreachable)
        self.request.update(allowUnpriced='false')
        with self.assertRaisesRegex(ValueError, 'No price'):
            self.call('run', adapter=unreachable)
        self.request.update(allowUnpriced=True)
        result = self.call('run', adapter=lambda *_: ('bad {extra}', None))
        self.assertEqual(1, result['calls'])
        self.assertEqual('budget', result['status'])

    def test_three_rounds_preserve_failure_and_pause_resume(self):
        self.request.update(steps=1, tasks=[self.tasks[key]['task'] for key in ('Single', 'Turn')])
        self.estimate()
        seen = []

        def fake(model, messages):
            seen.append(messages)
            if len(seen) == 1:
                raise TimeoutError('do not log this')
            return ('Offline' if len(seen) == 2 else 'Turn'), 10

        self.assertEqual('paused', self.call('pause')['status'])
        self.assertEqual(0, self.call('run', adapter=fake)['calls'])
        self.assertEqual('Timeout', self.call('resume', adapter=fake)['items'][0]['reason'])
        self.assertEqual('ready', self.call('resume', adapter=fake)['items'][0]['status'])
        self.request.update(steps=10)
        result = self.call('resume', adapter=fake)
        self.assertEqual('needsReview', result['status'])
        self.assertEqual(5, len(seen))
        self.assertEqual('InvalidParameters', result['items'][1]['reason'])
        self.assertEqual(3, len(result['items'][1]['history']))
        self.assertNotIn('do not log this', str(result))
        self.assertEqual(5, self.call('resume', adapter=fake)['calls'])

    def test_external_policy_changed_selection_and_review_only(self):
        self.settings.update(url='https://provider.invalid/v1/chat/completions')
        self.configure()
        with self.assertRaisesRegex(ValueError, 'disabled'):
            self.estimate()
        self.configure(True)
        self.request.update(mode='review')
        self.estimate()
        fake = lambda *_: ('Consider another tone', 12)
        with self.assertRaisesRegex(ValueError, 'permission'):
            self.call('run', adapter=fake)
        self.request.update(authorizeExternal=True)
        result = self.call('run', adapter=fake)
        with self.assertRaisesRegex(ValueError, 'Only finished'):
            agent(self.source, dict(op='diff', game=result['game'], items=result['items']), 'Debug')
        self.request.update(tasks=[self.tasks['Turn']['task']])
        with self.assertRaisesRegex(ValueError, 'changed'):
            self.call('run', adapter=fake)
        self.request.update(screenshots=['secret.png'])
        with self.assertRaisesRegex(ValueError, 'static text'):
            self.estimate()

    def test_key_naming_cannot_overwrite_existing_key(self):
        self.request.update(mode='name', language='zh-CN', label='加入对局')
        self.estimate()
        values = iter(['Single', 'JoinMatch'])
        result = self.call('run', adapter=lambda *_: (next(values), 10))
        self.assertEqual('JoinMatch', result['items'][0]['text'])
        self.assertEqual(2, result['calls'])

    def test_preflight_and_untrusted_cache(self):
        self.settings['keyEnv'] = 'AINATIVE_LOCALIZATION_KEY_UNUSED'
        self.configure()
        self.estimate()
        with patch.dict(os.environ, {'AINATIVE_LOCALIZATION_KEY_UNUSED': ''}):
            with self.assertRaisesRegex(ValueError, 'credential'):
                self.call('run')
        self.assertEqual(0, self.call('status')['calls'])
        self.call('run', adapter=lambda *_: ('Solo', 1))
        path, = self.cache.rglob('job-*.json')
        state = json.loads(path.read_bytes())
        state['limits']['budget'] *= 5
        path.write_text(json.dumps(state), encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'authorized'):
            self.call('resume')

    def test_pause_during_batch_and_exclude_private_columns(self):
        from localization_model import prompt
        task = dict(self.tasks['Turn'], terms=[dict(source='回合', translation='Turn', rule='required',
                                                   internalNote='private')])
        self.assertNotIn('private', str(prompt(task, 'translate', '', [])))
        self.request.update(tasks=[self.tasks[k]['task'] for k in ('Single', 'Turn')])
        self.estimate()

        def stop(*_):
            self.call('pause')
            return 'Solo', 22

        paused = self.call('run', adapter=stop)
        self.assertEqual('paused', paused['status'])
        self.assertEqual(1, paused['calls'])
        result = self.call('resume', adapter=lambda *_: ('Turn {0} {1}', 20))
        self.assertEqual('complete', result['status'])
        self.assertEqual(2, result['calls'])

    def test_memory_only_scope_cannot_be_expanded_by_cached_state(self):
        from localization_workbooks import transact
        task = self.tasks['Single']
        request = dict(op='diff', game=task['game'], items=[dict(task, text='Solo')])
        report = agent(self.source, request, 'Debug')
        agent(self.source, dict(request, op='apply', confirm=True, revision=report['revision']), 'Debug')
        transact(self.source, [dict(table='Strings', op='insert', values=dict(
            id='Other', zh_CN=task['source'], en='Local'))], expected=fingerprints(self.source), configuration='Debug')
        target, = agent(self.source, dict(op='export', ids=['Other']), 'Debug')['items']
        self.request.update(tasks=[target['task']])
        self.assertEqual([], self.estimate()['scope'])
        self.assertEqual(0, self.call('run')['calls'])
        path, = self.cache.rglob('job-*.json')
        state = json.loads(path.read_bytes())
        state['items'][0]['status'] = 'pending'
        path.write_text(json.dumps(state), encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Memory-only'):
            self.call('resume')
