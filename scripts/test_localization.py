"""Run the actual client compiler against both Excel catalogs and altered copies."""
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from test_localization_models import ModelTests
from localization_workbooks import fingerprints, transact
from localization import ROOT, TOOL, generate_keys


def run(*args, ok=True):
    result = subprocess.run(['dotnet', TOOL / 'bin/Debug/net10.0/AiNative.Config.Tool.dll', *args],
                            cwd=ROOT, capture_output=True, encoding='utf-8')
    if (result.returncode == 0) != ok:
        raise AssertionError(result)
    return json.loads(result.stdout)


class LocalizationTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.source = self.root / 'Localization'
        shutil.copytree(ROOT / 'examples/config/GridGame/Localization', self.source)

    def edit(self, field, value):
        args = ['export', '--root', self.source, '--table', 'Strings', '--key', '["Turn"]',
                '--field', field, '--value', json.dumps(value)]
        preview = run(*args)
        run(*args, '--apply', '--expected', preview['sourceHash'])

    def test_examples_have_complete_languages_and_matching_code(self):
        for game in ('GridGame', 'PhysicsSandbox'):
            source = ROOT / 'examples/config' / game / 'Localization'
            output = self.root / game
            report = run('localize', '--root', source, '--out', output, '--strict')
            self.assertEqual([], report['missing'])
            self.assertEqual([], report['warnings'])
            doc = json.loads((output / 'Localization.json').read_bytes())
            self.assertEqual(['zh-CN', 'en'], doc['Languages'])
            keys = ROOT / 'examples/unity' / game / 'Assets/Play/TextKeys.g.cs'
            self.assertEqual(keys.read_text(encoding='utf-8'), generate_keys(output).decode())
            values = {row['Key']: row['Values'] for row in doc['Rows']}
            self.assertEqual(['简体中文', 'English'], values['LanguageName'])
            self.assertEqual(['单机游戏', 'Single player'], values['Single'])
            from localization_boot import bootstrap
            config = json.loads((source / 'bootstrap.json').read_bytes())
            raw = run('localize-inspect', '--root', source)
            boot, reasons = bootstrap(doc, config, raw['rows'])
            required = ({'StartupProgress', 'StartupFailure', 'StartupRetry', 'LanguageName'} if game == 'GridGame'
                        else {'StartupFailure', 'Retry', 'LanguageName'})
            self.assertTrue(required <= reasons.keys())
            self.assertNotIn('Single', reasons)
            self.assertEqual(doc['Languages'], boot['Languages'])

    def test_missing_translation_warns_or_blocks_strict_publication(self):
        self.edit('en', None)
        report = run('localize', '--root', self.source)
        self.assertEqual(['Turn/en'], report['missing'])
        self.assertIn('Strings.xlsx/Strings!C', report['warnings'][0])
        output = self.root / 'bad'
        error = run('localize', '--root', self.source, '--out', output, '--strict', ok=False)
        self.assertEqual('MissingTranslation', error['code'])
        self.assertFalse(output.exists())

    def test_placeholder_mismatch_points_at_the_excel_cell(self):
        self.edit('en', 'Turn {0}')
        error = run('localize', '--root', self.source, ok=False)
        self.assertEqual('InvalidTranslation', error['code'])
        self.assertRegex(error['path'], r'Strings\.xlsx/Strings!C\d+$')

    def test_reordered_arguments_and_changed_words_do_not_change_keys(self):
        self.edit('en', 'Round {1} · {0}')
        run('localize', '--root', self.source, '--strict', '--out', self.root / 'new')
        doc = json.loads((self.root / 'new/Localization.json').read_bytes())
        self.assertEqual('Round {1} · {0}', next(r for r in doc['Rows'] if r['Key'] == 'Turn')['Values'][1])
        expected = ROOT / 'examples/unity/GridGame/Assets/Play/TextKeys.g.cs'
        self.assertEqual(expected.read_text(encoding='utf-8'), generate_keys(self.root / 'new').decode())

    def test_changing_both_languages_changes_the_compiled_signature(self):
        self.edit('en', 'Turn {0}')
        self.edit('zh_CN', '回合 {0}')
        output = self.root / 'changed'
        run('localize', '--root', self.source, '--strict', '--out', output)
        self.assertIn('Turn(GameLanguage language, object? arg0)', generate_keys(output).decode())
        keys = ROOT / 'examples/unity/GridGame/Assets/Play/TextKeys.g.cs'
        self.assertIn('Turn(GameLanguage language, object? arg0, object? arg1)', keys.read_text(encoding='utf-8'))

    def test_client_tables_are_excluded_from_server_build(self):
        output = self.root / 'server'
        run('build', '--root', self.source, '--target', 'server', '--out', output)
        self.assertEqual(['manifest.json'], [p.name for p in output.iterdir()])
        run('localize', '--root', self.source, '--target', 'server', ok=False)



    def extend(self):
        schema = json.loads((self.source / 'schema.json').read_bytes())
        schema['schemaVersion'] = 2
        schema['localization'] = dict(languages=['zh-CN', 'en'], sourceLanguage='zh-CN',
                                      roles=dict(Strings='Strings', Mail='Strings', Args='Parameters', Rules='Variants'),
                                      requiredCategories={'en': ['one', 'other']})
        table = schema['tables'][0]
        table['fields'].append(dict(name='context', type='string', nullable=True))
        table['fields'].append(dict(name='usage', type='string', nullable=True))
        schema['tables'].append(dict(table, name='Mail', file='Mail.xlsx'))
        for name, sheet, key, fields in [
                ('Args', 'Parameters', ['id', 'name'], 'id name position valueType role example'),
                ('Rules', 'Variants', ['id', 'language', 'parameter', 'match', 'value'],
                 'id language parameter match value text')]:
            schema['tables'].append(dict(table, name=name, file='Mail.xlsx', sheet=sheet, key=key, fields=[
                dict(name=f, type='int' if f == 'position' else 'string', nullable=f in ('example', 'text'))
                for f in fields.split()]))
        (self.source / 'schema.json').write_text(json.dumps(schema), encoding='utf-8')
        output = self.root / 'books'
        run('template', '--root', self.source, '--out', output)
        for book in output.glob('*.xlsx'):
            shutil.copyfile(book, self.source / book.name)
        return [
            dict(table='Mail', op='insert', values=dict(id='Unread', zh_CN='{count} 封', en='{count} messages',
                                                       context='private note')),
            dict(table='Args', op='insert', values=dict(id='Unread', name='count', position=0, valueType='int',
                                                       role='数量', example='12')),
            dict(table='Rules', op='insert', values=dict(id='Unread', language='en', parameter='count',
                                                        match='数量类别', value='one', text='{count} message')),
            dict(table='Strings', key=['Turn'], values={'en': 'Turn {1}, {0}'})]

    def test_bootstrap_dependencies_and_offline_languages(self):
        from localization_boot import bootstrap
        config = dict(keys=['Retry'], modules=['Launch'], roots=['Window'],
                      assets={'Window': dict(builtIn=True, requires=['Image']),
                              'Image': dict(builtIn=True, requires=['Material'])})
        table = dict(Languages=['zh-CN', 'en'], Rows=[
            dict(Key='Retry', Values=['重试', 'Retry {@Icon}'], Variants=[]),
            dict(Key='Icon', Values=['图', 'Icon'], Variants=[]),
            dict(Key='Error', Values=['错误', 'Error'], Variants=[]),
            dict(Key='Game', Values=['游戏', 'Game'], Variants=[])])
        sources = [dict(role='Strings', Data=dict(id='Error', category='Launch'), cells={'id': 'UI.xlsx/Main!A7'})]
        with self.assertRaisesRegex(ValueError, 'Window -> Image -> Material'):
            bootstrap(table, config, sources)
        config['assets']['Material'] = dict(builtIn=True)
        boot, reasons = bootstrap(table, config, sources)
        self.assertEqual({'Icon', 'Retry', 'Error'}, set(reasons))
        self.assertEqual(3, len(boot['Rows']))
        table['Rows'][1]['Values'][1] = ''
        with self.assertRaisesRegex(ValueError, 'Retry -> Icon'):
            bootstrap(table, config, sources)

    def test_manager_preview_apply_and_inverse_with_reference_check(self):
        from localization_editor import handle

        def use(**request):
            return handle(self.source, request, self.root, 'Debug')

        (self.root / 'Assets').mkdir()
        (self.root / 'Assets/Caller.cs').write_text('var caption = TextKeys.Turn(language, team, n);')
        report = use()
        row = next(r for r in report['rows'] if r['id'] == 'Turn')
        self.assertEqual(['Assets/Caller.cs#1'], row['refs'])
        with self.assertRaisesRegex(ValueError, 'Still referenced'):
            use(op='preview', revision=report['revision'], rows=[dict(row, delete=True)])
        insert = dict(id='Created', words=['启动', 'Launch'], table='Strings')
        preview = use(op='preview', revision=report['revision'], rows=[insert])
        self.assertNotIn('Created', [r['id'] for r in use()['rows']])
        written = use(op='apply', revision=report['revision'], plan=preview['plan'])
        self.assertIn('Created', [r['id'] for r in use()['rows']])
        inverse = use(op='preview', revision=written['revision'], rows=written['undo'])
        late = self.root / 'Assets/Late.cs'
        late.write_text('label.Set("Created");')
        with self.assertRaisesRegex(ValueError, 'Still referenced'):
            use(op='apply', revision=written['revision'], plan=inverse['plan'])
        late.unlink()
        use(op='apply', revision=written['revision'], plan=inverse['plan'])
        self.assertNotIn('Created', [r['id'] for r in use()['rows']])
        with self.assertRaisesRegex(ValueError, 'Source changed'):
            use(op='apply', revision=report['revision'], plan=preview['plan'])

    def translate(self, operation, **args):
        from localization_agent import execute
        from localization_editor import token
        return execute(self.source, dict({'game': 'local-' + token(str(self.source.resolve()))}, op=operation, **args), 'Debug')

    def approve(self, *items):
        preview = self.translate('diff', items=items)
        return self.translate('apply', confirm=True, items=items, revision=preview['revision'])

    def test_agent_isolation_approved_memory_lock_and_replay(self):
        task, = self.translate('export', ids=['Single'])['items']
        candidate = dict(task, text='Solo', reason='Menu width')
        before = fingerprints(self.source)
        preview = self.translate('preview', items=[candidate])
        self.assertIn('Solo', preview['catalog'])
        self.assertEqual(before, fingerprints(self.source))
        self.assertRaisesRegex(ValueError, 'Wrong game', self.translate, 'diff', items=[candidate], game='Other')
        self.assertRaisesRegex(ValueError, 'confirm', self.translate, 'apply', items=[candidate])
        result = self.approve(candidate)
        self.assertCountEqual(['Strings.xlsx', 'reviews.json'], result['written'])
        before = fingerprints(self.source)
        self.assertEqual([], self.approve(candidate)['written'])
        self.assertEqual(before, fingerprints(self.source))
        memory = self.translate('memory')['approved']
        self.assertEqual(['Solo'], [m['base'] for m in memory])
        transact(self.source, [dict(table='Strings', key=['Single'], values=dict(en='Manual'))],
                 expected=fingerprints(self.source), configuration='Debug')
        self.approve(dict(candidate, base='Manual', reason='Reviewed again'))
        history = self.translate('history', ids=['Single'])['records'][task['task']]['history']
        self.assertEqual('Manual', history[-1]['old'])
        self.assertEqual('Reviewed again', history[-1]['reason'])
        self.approve(dict(candidate, action='lock', base='Solo'))
        self.assertFalse(self.translate('export', ids=['Single'])['items'])
        self.assertEqual('Locked', self.approve(dict(candidate, text='Play'))['conflicts'][0]['conflict'])
        transact(self.source, [dict(table='Strings', op='insert', values=dict(
            id='Other', zh_CN=task['source'], en='Local'))], expected=fingerprints(self.source), configuration='Debug')
        match, = self.translate('export', ids=['Other'])['items']
        self.assertEqual('Solo', match['memory'])
        self.assertNotEqual(task['task'], match['task'])
        self.assertEqual(3, len(self.translate('history', ids=['Single'])['records'][task['task']]['history']))

    def test_agent_typed_branches_and_stale_human_edits(self):
        edits = self.extend()
        transact(self.source, edits, expected=fingerprints(self.source), configuration='Debug')
        default, one = self.translate('export', ids=['Unread'])['items']
        self.assertNotEqual(default['task'], one['task'])
        self.assertEqual('private note', one['context']['context'])
        self.assertEqual('12', one['parameters'][0]['example'])
        result = self.approve(dict(one, text='inbox'), dict(default, text='Inbox {count}'))
        self.assertEqual(['InvalidParameters'], result['invalid'][0]['quality']['errors'])
        self.assertIn('Mail.xlsx', result['written'])
        turn, = self.translate('export', ids=['Turn'])['items']
        change = dict(turn, text='Now {1} / {0}')
        diff = self.translate('diff', items=[change])
        self.edit('en', 'Hand edited {0} {1}')
        self.assertRaisesRegex(ValueError, 'latest diff', self.translate, 'apply', items=[change],
                               revision=diff['revision'], confirm=True)
        self.assertEqual('CellChanged', self.approve(change)['conflicts'][0]['conflict'])
        self.edit('zh_CN', '新回合 {0} {1}')
        self.assertEqual('SourceChanged', self.approve(change)['conflicts'][0]['conflict'])

    def test_agent_separate_projects_usage_and_exact_zero(self):
        from localization_agent import execute
        edits = self.extend()
        edits.append(dict(edits[2], values=dict(edits[2]['values'], match='指定数量', value='0', text='No mail')))
        transact(self.source, edits, expected=fingerprints(self.source), configuration='Debug')
        tasks = self.translate('export', ids=['Unread'])['items']
        zero, = [t for t in tasks if t['base'] == 'No mail']
        self.assertFalse(zero['quality']['errors'])
        self.approve(dict(zero, text='Empty inbox'))
        from localization_tasks import conditions
        self.assertEqual(zero['conditions'], conditions(dict(parameter='count', match='指定数量', value='0.0')))
        other = self.root / 'second' / self.root.name / 'Localization'
        shutil.copytree(self.source, other)
        with self.assertRaisesRegex(ValueError, 'another game'):
            execute(other, dict(op='export'), 'Debug')
        (other / 'reviews.json').unlink()
        request = dict(op='diff', game=zero['game'], items=[dict(zero, text='Nothing')])
        with self.assertRaisesRegex(ValueError, 'Wrong game'):
            execute(other, request, 'Debug')
        transact(self.source, [dict(table='Mail', key=['Unread'], values=dict(usage='对话'))],
                 expected=fingerprints(self.source), configuration='Debug')
        self.assertEqual([], self.translate('memory')['approved'])
        self.assertEqual('SourceChanged', self.approve(dict(zero, text='Nothing'))['conflicts'][0]['conflict'])

    def test_agent_real_glossary_changes_revoke_approval(self):
        import zipfile
        template = ROOT / 'templates/localization/Terms'
        terms = self.source / 'Terms'
        run('template', '--root', template, '--out', terms)
        shutil.copyfile(template / 'schema.json', terms / 'schema.json')
        book = terms / 'Terms.xlsx'
        with zipfile.ZipFile(book) as original:
            parts = {n: original.read(n) for n in original.namelist()}

        def set_term(target):
            values = ['Mode', 'Menu', 'Single', 'en', '单人', '单机|独玩', 'required', target]
            cells = ''.join(f'<x:c r="{col}7" t="inlineStr"><x:is><x:t>{value}</x:t></x:is></x:c>'
                            for col, value in zip('ABCDEFGH', values))
            row = f'<x:row r="7">{cells}</x:row>'
            with zipfile.ZipFile(book, 'w') as changed:
                for name, raw in parts.items():
                    if name.endswith('sheet1.xml'):
                        raw = raw.replace(b'</x:sheetData>', row.encode() + b'</x:sheetData>')
                    changed.writestr(name, raw)

        set_term('Solo')
        task, = self.translate('export', ids=['Single'])['items']
        self.assertEqual(['MissingTerm/Mode'], task['quality']['errors'])
        self.approve(dict(task, text='Solo'))
        task, = self.translate('export', ids=['Single'])['items']
        self.assertEqual('approved', task['review'])
        self.assertFalse(task['stale'])
        set_term('Offline')
        self.assertEqual([], self.translate('memory')['approved'])
        self.assertTrue(self.translate('query', ids=['Single'])['items'][0]['stale'])
        self.assertEqual('SourceChanged', self.approve(dict(task, text='Solo mode'))['conflicts'][0]['conflict'])

    def test_local_quality_and_rich_text(self):
        from localization_quality import check
        task = dict(source='<b>任务 3 {x}!</b>', terms=[
            dict(rule='required', id='Quest', translation='quest'),
            dict(rule='forbidden', id='Task', translation='task')],
            parameters=[], omit=[], context=dict(maxLength=3))
        bad = check(task, '<b>task 4 {x}</i>')
        self.assertCountEqual(['InvalidTags', 'MissingTerm/Quest', 'ForbiddenTerm/Task'], bad['errors'])
        self.assertCountEqual(['Numbers', 'Length'], bad['warnings'])
        self.assertEqual([], check(task, '<b>{x} quest 3 {x}</b>')['errors'])
        task.update(source='获得 {@Gold} {{{0}}}', terms=[])
        self.assertEqual([], check(task, '{0} {@Gold}')['errors'])
        self.assertEqual(['InvalidParameters'], check(task, '{0} {@Diamond}')['errors'])

    def test_trial_conflicts_history_and_selective_restore(self):
        from localization_trial import execute

        def trial(operation, name='draft', **values):
            return execute(self.source, self.root / 'cache', dict(op=operation, name=name, **values), 'Debug')

        trial('checkpoint', 'start')
        trial('save', changes=[dict(id='Turn', language='en', value='Round {0} {1}'),
                               dict(id='Single', language='en', value='Solo')])
        self.edit('en', 'Human {0} {1}')
        report = trial('diff')
        self.assertEqual('CellChanged', report['conflicts'][0]['reason'])
        self.assertEqual('Single', report['changes'][0]['id'])
        trial('apply', revision=report['revision'])
        self.assertEqual('Human {0} {1}', run('get', '--root', self.source, '--table', 'Strings',
                                               '--key', '["Turn"]')['en'])
        self.assertEqual([], trial('diff')['changes'])
        self.edit('zh_CN', '新回合 {0} {1}')
        self.assertEqual('SourceChanged', trial('diff')['conflicts'][0]['reason'])
        with self.assertRaisesRegex(ValueError, 'Choose'):
            trial('diff', 'start')
        stale = trial('diff', 'start', selected=[['Turn', 'en']])
        self.assertEqual('SourceChanged', stale['conflicts'][0]['reason'])
        source = dict(selected=[['Turn', 'zh-CN']])
        restore = trial('diff', 'start', **source)
        self.assertEqual([], restore['conflicts'])
        self.assertEqual(1, len(restore['changes']))
        trial('apply', 'start', revision=restore['revision'], **source)
        restored = run('get', '--root', self.source, '--table', 'Strings', '--key', '["Turn"]')
        self.assertEqual(restore['changes'][0]['value'], restored['zh_CN'])
        self.assertEqual('Human {0} {1}', restored['en'])
        selection = dict(selected=[['Single', 'en']])
        restore = trial('diff', 'start', **selection)
        self.assertEqual(1, len(restore['changes']))
        trial('apply', 'start', revision=restore['revision'], **selection)
        self.assertEqual('Single player', run('get', '--root', self.source, '--table', 'Strings',
                                              '--key', '["Single"]')['en'])

    def test_lenient_preview_preserves_last_valid_cell_without_publishing(self):
        from localization_reload import build
        old = json.loads(build(self.source, configuration='Debug')['catalog'])
        self.edit('en', 'Broken')
        before = fingerprints(self.source)
        with self.assertRaisesRegex(ValueError, 'InvalidTranslation'):
            build(self.source, configuration='Debug')
        preview = build(self.source, old, 'Debug')
        self.assertEqual(1, len(preview['warnings']))
        self.assertEqual(old, json.loads(preview['catalog']))
        self.assertEqual(before, fingerprints(self.source))

    def test_three_roles_upgrade_move_and_duplicate(self):
        edits = self.extend()
        before = transact(self.source, edits, configuration='Debug')['before']
        transact(self.source, edits, expected=before, configuration='Debug')
        output = self.root / 'compiled'
        run('localize', '--root', self.source, '--strict', '--out', output)
        self.assertIn('Unread(GameLanguage language, int @count)', generate_keys(output).decode())
        data = (output / 'Localization.json').read_text()
        self.assertNotIn('private note', data)
        self.assertEqual(2, json.loads(data)['FormatVersion'])
        moved = dict(edits[0], table='Strings')
        with self.assertRaisesRegex(ValueError, 'DuplicateKey'):
            transact(self.source, [moved], configuration='Debug')
        transact(self.source, [moved, dict(table='Mail', op='delete', key=['Unread'])],
                 expected=fingerprints(self.source), configuration='Debug')
        run('localize', '--root', self.source, '--strict', '--out', self.root / 'moved')
        self.assertEqual(generate_keys(output), generate_keys(self.root / 'moved'))
        self.assertEqual(data, (self.root / 'moved/Localization.json').read_text())

    def test_invalid_edits_leave_workbooks_untouched(self):
        edits = self.extend()
        before = fingerprints(self.source)
        with self.assertRaisesRegex(ValueError, 'MissingTranslation'):
            transact(self.source, edits[:2], expected=before, configuration='Debug')
        edits.append(dict(edits[2], values=dict(edits[2]['values'], value='few', text='{typo}')))
        with self.assertRaises(ValueError) as caught:
            transact(self.source, edits, expected=before, configuration='Debug')
        self.assertEqual('Mail.xlsx/Variants!F8', json.loads(str(caught.exception))['path'])
        for edit in [dict(edits[0], values={}), dict(edits[3], values={'en': 123})]:
            with self.assertRaisesRegex(ValueError, 'EmptyEdit|InvalidValue'):
                transact(self.source, [edit], expected=before, configuration='Debug')
        self.assertEqual(before, fingerprints(self.source))

    def test_interrupted_transaction_blocks_publication_until_recovery(self):
        from localization_workbooks import digest, rollback
        book = self.source / 'Strings.xlsx'
        backup = self.root / 'before.xlsx'
        shutil.copyfile(book, backup)
        self.edit('en', 'Altered {1} by {0}')
        journal = self.source / '.localization-recovery'
        journal.mkdir()
        shutil.copyfile(backup, journal / book.name)
        (journal / 'transaction.json').write_text(json.dumps({book.name: [digest(backup), digest(book)]}))
        error = run('localize', '--root', self.source, '--strict', ok=False)
        self.assertEqual('PendingRecovery', error['code'])
        self.assertEqual([book.name], rollback(self.source))
        self.assertEqual(digest(backup), digest(book))
        run('localize', '--root', self.source, '--strict')

    def test_second_write_failure_rolls_back_and_stale_preview_is_rejected(self):
        from unittest.mock import patch
        from game_files import atomic_write
        edits = self.extend()
        before = fingerprints(self.source)
        writes = []

        def fail_second(path, data):
            writes.append(path)
            if len(writes) == 2:
                raise OSError('injected')
            atomic_write(path, data)

        with patch('localization_workbooks.atomic_write', fail_second), self.assertRaisesRegex(ValueError, 'injected'):
            transact(self.source, edits, expected=before, configuration='Debug')
        self.assertEqual(3, len(writes))
        self.assertEqual(before, fingerprints(self.source))
        self.edit('en', 'Turn {1} by {0}')
        with self.assertRaisesRegex(ValueError, 'Source changed'):
            transact(self.source, edits, expected=before, configuration='Debug')


if __name__ == '__main__':
    unittest.main()
