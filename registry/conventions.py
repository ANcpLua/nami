"""What a name means today: the names of the pinned conventions, and the names that stopped being valid.

An agent knows OpenTelemetry's names from its training, so it asks for names the current registry no longer
defines. `registry/resolved.json` cannot answer that: materialize.py drops core's moved definitions, and a name a
registry deletes leaves no trace in it. This module keeps the answer, from four sources in falling precedence:

1. the effective registry: names that are valid today, and those it still defines as deprecated;
2. definitions a pinned registry keeps only as a pointer (`dependency_resolution: {exclude: true}`), such as core's
   `gen_ai.system`, whose note says where the name went;
3. OpenTelemetry's schema file of the pinned core release (`schemas/<version>`), the machine-readable history of
   every rename since 1.0;
4. `registry/removed.json`: names that vanished without any of the above when a pin moved. generate.py appends to it.

A name that went without a declared successor carries what the GenAI changelog says about it, word for word.

A later source never overrides an earlier one: `enduser.id` was once renamed to `user.id`, came back and has since
moved to another repository, and only the pinned definition knows that.
"""
import json
import re

# kind, the registry's field, the property that names a definition
KINDS = (('attribute', 'attributes', 'key'), ('metric', 'metrics', 'name'), ('span', 'spans', 'type'), ('event', 'events', 'name'))
GENAI_REPOSITORY = 'open-telemetry/semantic-conventions-genai'
MAX_CHANGELOG_ITEMS = 3


def one_line(text):
    """Text on one line; a Markdown link keeps its words and loses its address."""
    return re.sub(r'\[([^\]]+)\]\([^)]+\)', r'\1', ' '.join((text or '').split()))


def version_key(version):
    return tuple(int(part) for part in version.split('.'))


def renames(schema):
    """{kind: {old: [(version, new), ...]}} from an OpenTelemetry schema file. A rename that applies to named metrics
    or spans only is left out: the same key means something else elsewhere, so it says nothing about the key itself."""
    found = {'attribute': {}, 'metric': {}}
    for version, sections in schema['versions'].items():
        for section in (sections or {}).values():
            for change in section.get('changes') or []:
                for what, body in change.items():
                    if what == 'rename_metrics':
                        pairs, kind = body, 'metric'
                    elif what == 'rename_attributes' and set(body) == {'attribute_map'}:
                        pairs, kind = body['attribute_map'], 'attribute'
                    else:
                        continue
                    for old, new in pairs.items():
                        found[kind].setdefault(old, []).append((version, new))
    return found


def changelog_bullets(texts):
    """The list items of changelog texts, without their pull request references."""
    for text in texts:
        items = re.split(r'^(?:- |#+ )', text, flags=re.M) if re.search(r'^- ', text, re.M) else [text]
        for item in items:
            item = re.sub(r'\(\[#\d+\]\([^)]+\)\)', '', item)
            if item.strip(): yield one_line(item)


def declared_successors(text):
    """The (old, new) pairs a changelog sentence states outright: "Rename `a` to `b`", "Replace `a` with `b`", and
    "Remove `a` and `b`. Use `c` and `d` instead", which pairs them in order."""
    pairs = re.findall(r'(?:Rename|Replace) `([^`]+)` (?:to|with) `([^`]+)`', text)
    names = r'(`[^`]+`(?:(?:, (?:and )?| and )`[^`]+`)*)'
    for gone, use in re.findall(rf'Remove {names}\. Use {names} instead', text):
        old, new = (re.findall(r'`([^`]+)`', part) for part in (gone, use))
        if len(old) == len(new): pairs += zip(old, new)
    return pairs


def definitions(normalized):
    """Every definition of the effective registry as (kind, name, definition)."""
    catalog = normalized['attribute_catalog']
    for kind, field, identity in KINDS:
        for value in normalized['registry'][field]:
            definition = catalog[value] if kind == 'attribute' else value
            yield kind, definition[identity], definition


def pointers(raw):
    """Definitions the dependencies exclude from resolution: they only say where a name went."""
    for dependency in raw.get('dependencies', {}).values():
        for kind, field, identity in KINDS:
            for definition in dependency['registry'].get(field, []):
                if definition.get('annotations', {}).get('dependency_resolution', {}).get('exclude') and definition.get('deprecated'):
                    yield kind, definition[identity], definition


def described(entry, definition):
    entry['brief'] = one_line(definition.get('brief'))
    kind = definition.get('type') if entry['kind'] == 'attribute' else None
    if isinstance(kind, dict):
        entry['type'] = 'enum'
        entry['values'] = [str(member.get('value', member['id'])) for member in kind['members'] if not member.get('deprecated')]
    elif kind:
        entry['type'] = kind
    return entry


def build(raw, normalized, schema, removed, changelog, sources, schema_urls):
    """The sorted entries. `changelog` holds GenAI's changelog texts, oldest first; `sources` is {core|genai: {version, commit, as_of}}; `schema_urls` maps a schema URL to its source."""
    entries = {}
    history = renames(schema)

    def latest(kind, name):
        return max(history.get(kind, {}).get(name, []), key=lambda rename: version_key(rename[0]), default=None)

    for kind, name, definition in definitions(normalized):
        deprecated = definition.get('deprecated')
        entry = {'name': name, 'kind': kind, 'status': 'deprecated' if deprecated else 'current',
                 'stability': definition.get('stability', 'development'),
                 'specification': schema_urls[definition['annotations']['nami.source_schema']]}
        described(entry, definition)
        if deprecated:
            entry['replaced_by'] = deprecated.get('renamed_to')
            entry['note'] = (one_line(deprecated.get('note'))
                             or (f"Replaced by `{deprecated['renamed_to']}`." if deprecated.get('renamed_to') else 'Deprecated.'))
            rename = latest(kind, name)
            if rename: entry['changed_in'] = rename[0]
        entries[kind, name] = entry

    def is_current(kind, name):
        return entries.get((kind, name), {}).get('status') == 'current'

    def successor(kind, name):
        """The valid name at the end of the rename chain, or None when the chain ends at a name that is gone too."""
        seen = set()
        while name not in seen:
            seen.add(name)
            if len(seen) > 1 and is_current(kind, name): return name
            following = entries.get((kind, name), {}).get('replaced_by') or (latest(kind, name) or (None, None))[1]
            if not following: return None
            name = following
        return None

    for kind, name, definition in pointers(raw):
        if (kind, name) in entries: continue
        deprecated = definition['deprecated']
        note = (one_line(deprecated.get('note'))
                or (f"Replaced by `{deprecated['renamed_to']}`." if deprecated.get('renamed_to') else 'Deprecated.'))
        rename = latest(kind, name)
        quoted = {target for target in re.findall(r'`([^`]+)`', note) if any(is_current(other, target) for other, _, _ in KINDS)}
        entry = described({'name': name, 'kind': kind, 'status': 'deprecated', 'specification': 'core', 'note': note}, definition)
        # The note is the registry's word of today. An older rename counts only where the note names the same target.
        replaced_by = deprecated.get('renamed_to') or (next(iter(quoted)) if len(quoted) == 1 else None)
        if replaced_by and is_current(kind, replaced_by):
            entry['replaced_by'] = replaced_by
            if rename and successor(kind, name) == replaced_by: entry['changed_in'] = rename[0]
        elif GENAI_REPOSITORY in (deprecated.get('note') or ''):
            # Core points to the GenAI registry, and that registry, pinned here, defines it no more.
            named = [target for target in re.findall(r'`([^`]+)`', note) if target != name]
            entry.update(status='removed', specification='genai',
                         note=(f"{note} The GenAI conventions do not define that name as of {sources['genai']['as_of']} either."
                               if named else f"Moved to the GenAI conventions, which do not define it as of {sources['genai']['as_of']}."))
        entries[kind, name] = entry

    for kind, names in history.items():
        for name in names:
            if (kind, name) in entries: continue
            version, target = latest(kind, name)
            valid = successor(kind, name)
            entry = {'name': name, 'kind': kind, 'status': 'removed', 'specification': 'core', 'changed_in': version,
                     'note': f'Renamed to `{target}` in core v{version}.'}
            if valid: entry['replaced_by'] = valid
            if valid != target: entry['note'] += ' That name is not valid any more either.'
            entries[kind, name] = entry

    for gone in removed:
        key = gone['kind'], gone['name']
        if key in entries: continue
        entry = {'name': gone['name'], 'kind': gone['kind'], 'status': 'removed', 'specification': gone['specification'],
                 'changed_in': gone['on'], 'note': gone['note']}
        if gone.get('type'): entry['type'] = gone['type']
        if gone.get('replaced_by'):
            # removed.json keeps the successor the registry declared when the name went; it may be gone by now too.
            target = gone['replaced_by']
            valid = target if is_current(gone['kind'], target) else successor(gone['kind'], target)
            if valid: entry['replaced_by'] = valid
            if valid != target:
                entry['note'] += f' `{target}` is not valid any more either' + (f'; its successor is `{valid}`.' if valid else '.')
        entries[key] = entry

    bullets = list(changelog_bullets(changelog))
    for (kind, name), entry in entries.items():
        if entry['status'] == 'removed' and entry['specification'] == 'genai' and not entry.get('replaced_by'):
            # A template's changelog entry may name its keys: `gen_ai.prompt.variable.<key>`.
            said = [bullet for bullet in bullets if re.search(f'`{re.escape(name)}(`|\\.<)', bullet)][-MAX_CHANGELOG_ITEMS:]
            if said: entry['note'] += ' GenAI changelog: ' + ' / '.join(said)
            declared = {target for bullet in said for old, target in declared_successors(bullet) if old == name}
            if len(declared) == 1 and is_current(kind, *declared): entry['replaced_by'] = declared.pop()
    for (kind, name), entry in entries.items():
        # The note names one successor that is gone itself, and that one has a valid successor: no dead end for the reader.
        between = {target for target in re.findall(r'`([^`]+)`', entry.get('note', '').split(' GenAI changelog: ')[0]) if target != name}
        if entry['status'] == 'removed' and not entry.get('replaced_by') and len(between) == 1:
            following = entries.get((kind, *between), {}).get('replaced_by')
            if following: entry.update(replaced_by=following, note=f"{entry['note']} Its successor is `{following}`.")
    for (kind, name), entry in entries.items():
        for empty in [key for key, value in entry.items() if value in (None, '', [])]: del entry[empty]
        if 'replaced_by' in entry and not is_current(kind, entry['replaced_by']):
            raise RuntimeError(f"{kind} {name} names {entry['replaced_by']} as its successor, which is not valid today.")
    return [entries[key] for key in sorted(entries, key=lambda key: (key[1], key[0]))]


def vanished(before, after, raw, pins, sources, known, upstream_subjects):
    """The names the registry before a pin move defined and the pinned sources after it do not mention any more, as
    entries for removed.json. A definition that became a pointer (`raw`) has moved, not vanished, and nami's own names
    are not the conventions' to remove. What the registry said about a name before it went, a successor or a note,
    goes along. `upstream_subjects(source, name)` gives the upstream commit subjects of the move that name it."""
    defined = {(kind, name) for kind, name, _ in definitions(after)} | {(kind, name) for kind, name, _ in pointers(raw)}
    # A span type is an identifier of the registry, not a name telemetry carries, and upstream reorganizes them often.
    listed = {(gone['kind'], gone['name']) for gone in known}
    for kind, name, definition in definitions(before):
        if kind == 'span' or (kind, name) in defined or (kind, name) in listed: continue
        schema = definition['annotations']['nami.source_schema']
        if schema == before.get('schema_url'): continue
        source = 'core' if re.fullmatch(r'https://opentelemetry\.io/schemas/(?:semconv-dev/\d+\.\d+\.\d+-dev|\d+\.\d+\.\d+)', schema) else 'genai'
        kind_of_value = definition.get('type') if kind == 'attribute' and isinstance(definition.get('type'), str) else None
        deprecated = definition.get('deprecated') or {}
        renamed_to, last_note = deprecated.get('renamed_to'), one_line(deprecated.get('note'))
        note = f"Removed from the {source} conventions between {pins[source][:8]} and {sources[source]['commit'][:8]}; " + (
            f"it was deprecated before, renamed to `{renamed_to}`." if renamed_to else "the registry declares no successor.")
        if last_note: note += ' Its last note: ' + last_note
        said = upstream_subjects(source, name)
        if said: note += ' Upstream commit: ' + ' / '.join(said)
        yield {'kind': kind, 'name': name, 'specification': source, 'on': sources[source]['as_of'], 'note': note,
               **({'replaced_by': renamed_to} if renamed_to else {}), **({'type': kind_of_value} if kind_of_value else {})}


def render(sources, entries):
    """One name per line, so a pin move shows in Git as the names it changed."""
    lines = ',\n'.join(json.dumps(entry, ensure_ascii=False, separators=(',', ':')) for entry in entries)
    head = json.dumps(sources, ensure_ascii=False, sort_keys=True, indent=2)
    return f'{{"sources":{head},\n"names":[\n{lines}\n]}}\n'
