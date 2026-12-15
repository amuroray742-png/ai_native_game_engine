"""Stage edits against a snapshot, validate all books and recover interrupted replacements."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from game_files import atomic_write, exclusive
from localization import TOOL


def compiler(root, command, *args, configuration='Release'):
    dll = TOOL / f'bin/{configuration}/net10.0/AiNative.Config.Tool.dll'
    result = subprocess.run(['dotnet', dll, command, '--root', root, *args],
                            encoding='utf-8', capture_output=True)
    if result.returncode:
        raise ValueError(result.stdout or result.stderr)
    return json.loads(result.stdout)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest() if path.exists() else None


def files(root):
    names = {'schema.json', 'reviews.json'}
    for table in json.loads((root / 'schema.json').read_bytes())['tables']:
        name = table['file']
        if Path(name).name != name or '\\' in name or not name.endswith('.xlsx'):
            raise ValueError(f'Invalid workbook {name}')
        names.add(name)
    for name in sorted(names):
        path = root / name
        if path.is_symlink():
            raise ValueError(f'Refusing linked source {path}')
        yield path


def fingerprints(root):
    return {path.name: digest(path) for path in files(root)}


def check_source(path, expected):
    if path.is_symlink() or digest(path) != expected or (path.parent / ('~$' + path.name)).exists():
        raise ValueError(f'Workbook open or changed: {path}')


def rollback(root):
    journal = root / '.localization-recovery'
    record = json.loads((journal / 'transaction.json').read_bytes())
    restored, pending = [], []
    for name, (old, new) in reversed(list(record.items())):
        if Path(name).name != name or not (name == 'reviews.json' or name.endswith('.xlsx')):
            raise ValueError('Invalid recovery entry')
        path = root / name
        backup = journal / name
        try:
            if digest(path) == old:
                continue
            check_source(path, new)
            if old is None:
                path.unlink()
            elif digest(backup) == old:
                atomic_write(path, backup.read_bytes())
            else:
                raise ValueError('Backup changed')
            restored.append(name)
        except (OSError, ValueError):
            pending.append(name)
    if pending:
        raise ValueError(f'Restored {restored}, manual recovery required {pending} in {journal}')
    shutil.rmtree(journal)
    return restored


def commit(root, before, updates, guard=None):
    journal = root / '.localization-recovery'
    changes = {name: (before[name], hashlib.sha256(data).hexdigest()) for name, data in updates.items()}
    if not updates:
        return []
    with tempfile.TemporaryDirectory(dir=root) as temp:
        stage = Path(temp) / 'rollback'
        stage.mkdir()
        for name in updates:
            if before[name] is not None:
                shutil.copyfile(root / name, stage / name)
                check_source(stage / name, before[name])
        (stage / 'transaction.json').write_text(json.dumps(changes), encoding='utf-8')
        for name, expected in before.items():
            check_source(root / name, expected)
        if guard:
            guard()
        stage.rename(journal)
        replaced = []
        try:
            for name, data in updates.items():
                check_source(root / name, before[name])
                atomic_write(root / name, data)
                replaced.append(name)
            for name, expected in before.items():
                check_source(root / name, changes[name][1] if name in changes else expected)
            if guard:
                guard()
            journal.rename(stage)
            return replaced
        except BaseException as error:
            restored = rollback(root)
            raise ValueError(f'Replaced {replaced}, restored {restored}: {error}') from error


def transact(root, edits, *, expected=None, reviews=None, strict=True, configuration='Release', preview=None,
             guard=None):
    root = root.resolve()
    with exclusive(root / '.localization.lock'), tempfile.TemporaryDirectory() as temp:
        if (root / '.localization-recovery').exists():
            raise ValueError('Unfinished transaction, inspect the journal and run --recover')
        before = fingerprints(root)
        if expected is not None and expected != before:
            raise ValueError('Source changed. Refresh the diff.')
        source, output = Path(temp) / 'source', Path(temp) / 'output'
        source.mkdir()
        for name, value in before.items():
            if value is not None:
                shutil.copyfile(root / name, source / name)
                check_source(source / name, value)
        changes = Path(temp) / 'changes.json'
        changes.write_text(json.dumps(edits), encoding='utf-8')
        report = compiler(source, 'localize-copy', '--changes', changes, '--out', output,
                          *(['--strict'] if strict else []), configuration=configuration)
        updates = {p.name: p.read_bytes() for p in output.glob('*.xlsx') if digest(p) != before[p.name]}
        if reviews is not None:
            updates['reviews.json'] = (json.dumps(reviews, ensure_ascii=False, indent=2) + '\n').encode()
        if preview:
            preview(output)
        if guard:
            guard()
        written = commit(root, before, updates, guard) if expected is not None else []
        return dict(report, before=before, changes=edits, written=written)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--changes', type=Path)
    parser.add_argument('--apply', type=Path, help='Previous preview JSON')
    parser.add_argument('--recover', action='store_true')
    args = parser.parse_args()
    if args.recover:
        with exclusive(args.root / '.localization.lock'):
            print(json.dumps({'restored': rollback(args.root)}))
    else:
        previous = json.loads(args.apply.read_bytes()) if args.apply else None
        edits = previous['changes'] if previous else json.loads(args.changes.read_bytes())
        print(json.dumps(transact(args.root, edits, expected=previous['before'] if previous else None)))
