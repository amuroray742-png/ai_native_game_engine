"""Developer-only glossary, rich text, and translation checks."""
from collections import Counter
import re

from localization_workbooks import compiler

TAG = re.compile(r'<(/?)([A-Za-z][\w-]*|#[a-fA-F0-9]{6,8})([^<>]*)>')
SLOT = re.compile(r'\{\{|}}|\{(@?[a-zA-Z_0-9]+)(?::[^{}]*)?\}')
SINGLE = {'br', 'sprite', 'space', 'page', 'quad', 'pos'}


def glossary(root, languages, configuration):
    folder = root / 'Terms'
    if not folder.exists():
        return []
    terms = []
    for row in compiler(folder, 'localize-inspect', configuration=configuration)['rows']:
        term = row['Data']
        if (row['role'] != 'Terms' or term['language'] not in languages or
                term['rule'] not in ('required', 'suggested', 'forbidden') or
                not term['source'].strip() or not term['translation'].strip()):
            raise ValueError(f"Invalid term at {row['cells']['id']}")
        terms.append(term)
    return sorted(terms, key=lambda t: t['id'])


def applicable(terms, text, language, context, key):
    result = []
    for term in terms:
        if term['language'] != language or term.get('scope') not in (
                None, '', key, context.get('module'), context.get('category')):
            continue
        sources = [term['source'], *(term.get('synonyms') or '').split('|')]
        if any(s.strip().casefold() in text.casefold() for s in sources if s.strip()):
            result.append(term)
    return result


def tags(text):
    opened, counts = [], Counter()
    for found in TAG.finditer(text):
        end, name, extra = found.groups()
        name = 'color' if name.startswith('#') else name.lower()
        if end:
            if not opened or opened.pop() != name or extra.strip():
                return None
        else:
            counts[name] += 1
            if name not in SINGLE and not extra.rstrip().endswith('/'):
                opened.append(name)
    if opened or re.search(r'</?[a-zA-Z#]', TAG.sub('', text)):
        return None
    return counts


def check(task, text):
    errors, warnings = [], []
    source = task['source']
    if not isinstance(text, str) or not text.strip():
        return dict(errors=['MissingTranslation'], warnings=[])
    if tags(text) is None or tags(text) != tags(source):
        errors.append('InvalidTags')
    def parameters(value):
        return {m[1] for m in SLOT.finditer(value) if m[1]}

    required = parameters(source)
    actual = parameters(text)
    declared = {p['name'] for p in task['parameters']}
    optional = set(task['omit']) | {p['name'] for p in task['parameters'] if p['role'] == '条件'}
    if required - optional - actual or actual - required - declared:
        errors.append('InvalidParameters')
    for term in task['terms']:
        used = term['translation'].casefold() in text.casefold()
        if term['rule'] == 'suggested' and not used:
            warnings.append('SuggestedTerm/' + term['id'])
        elif term['rule'] == 'required' and not used:
            errors.append('MissingTerm/' + term['id'])
        elif term['rule'] == 'forbidden' and used:
            errors.append('ForbiddenTerm/' + term['id'])

    def numbers(value):
        return sorted(re.findall(r'\d+', SLOT.sub('', TAG.sub('', value))))

    if numbers(text) != numbers(source):
        warnings.append('Numbers')
    if (source[-1:] in ('?', '？', '!', '！')) != (text[-1:] in ('?', '？', '!', '！', '؟')):
        warnings.append('Punctuation')
    limit = int(task['context'].get('maxLength') or 0)
    if limit and len(TAG.sub('', text)) > limit:
        warnings.append('Length')
    return dict(errors=errors, warnings=warnings)
