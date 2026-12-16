#!/usr/bin/env python3
"""Validate immutable upstream schemas, materialize them, and run Weaver targets."""
from __future__ import annotations

import argparse
import datetime
import io
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import textwrap

import conventions
from materialize import materialize

ROOT = Path(__file__).resolve().parent.parent
CORE_TAG = 'v1.45.0'
CORE_COMMIT = 'fb30ca17193b551473b1f43c315482918ab6987c'
GENAI_COMMIT = 'c88deb2806025eff4778cf9e5ab09994072f0c47'


def pinned_weaver_version():
    """mise.toml is the one place that names the Weaver version; everything else reads it from there."""
    match=re.search(r'^"github:open-telemetry/weaver"\s*=\s*"([^"]+)"\s*$',(ROOT/'mise.toml').read_text(),re.M)
    if not match: raise RuntimeError('mise.toml pins no "github:open-telemetry/weaver" version.')
    return match.group(1)


WEAVER_VERSION = pinned_weaver_version()
CORE_URL = 'https://github.com/open-telemetry/semantic-conventions.git'
GENAI_URL = 'https://github.com/open-telemetry/semantic-conventions-genai.git'
REMOVED = ROOT/'registry/removed.json'

# Signal groups of core v1.45.0 that Weaver 0.29 reports without a requirement level, with the
# authored file of each. Only these groups, in these files, at that commit are accepted.
CORE_GROUPS_WITHOUT_REQUIREMENT_LEVEL = {
    'event.azure.resource.log': 'azure/events.yaml',
    'event.db.client.operation.exception': 'db/events.yaml',
    'event.exception': 'exceptions/events.yaml',
    'event.faas.invocation.exception': 'faas/events.yaml',
    'event.http.client.request.exception': 'http/events.yaml',
    'event.http.server.request.exception': 'http/events.yaml',
    'event.messaging.create.exception': 'messaging/events.yaml',
    'event.messaging.process.exception': 'messaging/events.yaml',
    'event.messaging.receive.exception': 'messaging/events.yaml',
    'event.messaging.send.exception': 'messaging/events.yaml',
    'event.messaging.settle.exception': 'messaging/events.yaml',
    'event.rpc.client.call.exception': 'rpc/events.yaml',
    'event.rpc.server.call.exception': 'rpc/events.yaml',
    'event.session.end': 'session/events.yaml',
    'event.session.start': 'session/events.yaml',
    'span.db.client': 'db/spans.yaml',
}


def run(args, **kwargs):
    result = subprocess.run(args, cwd=ROOT, text=True, capture_output=True, **kwargs)
    if result.returncode:
        raise RuntimeError(f"{' '.join(map(str,args))}\n{result.stdout}\n{result.stderr}")
    return result


def pinned_model(url, ref, sibling, cache, destination):
    """Read git objects, never a possibly modified developer worktree."""
    source = ROOT.parent / sibling
    if not (source / '.git').exists() or subprocess.run(['git','-C',str(source),'cat-file','-e',ref+'^{commit}'],capture_output=True).returncode:
        source = cache / sibling
        if not (source / '.git').exists():
            source.parent.mkdir(parents=True, exist_ok=True)
            run(['git','clone','--no-checkout','--filter=blob:none',url,str(source)])
        # A warm cache already holds the pinned commit, so the check runs without the network. The cache is a
        # partial clone, where cat-file would fetch a missing commit by itself; protocol.allow=never keeps the
        # question local, so a missing pin still goes through the fetch below.
        if subprocess.run(['git','-c','protocol.allow=never','-C',str(source),'cat-file','-e',ref+'^{commit}'],capture_output=True).returncode:
            run(['git','-C',str(source),'fetch','--depth','1','origin',ref])
    commit = run(['git','-C',str(source),'rev-parse',ref+'^{commit}']).stdout.strip()
    data = subprocess.run(['git','-C',str(source),'archive',commit,'model'],check=True,capture_output=True).stdout
    destination.mkdir(parents=True,exist_ok=True)
    with tarfile.open(fileobj=io.BytesIO(data)) as archive:
        archive.extractall(destination,filter='data')
    return commit,source


def commit_date(source,commit):
    """The UTC day of a pinned commit: the day nami's knowledge of that registry ends."""
    seconds=int(run(['git','-C',str(source),'show','-s','--format=%ct',commit]).stdout)
    return datetime.datetime.fromtimestamp(seconds,datetime.timezone.utc).date().isoformat()


def genai_changelog(source,commit):
    """GenAI's released changelog and its fragments of the release in the making, the newest last."""
    fragments=run(['git','-C',str(source),'ls-tree','--name-only',commit,'changelog.d/']).stdout.split('\n')
    return [run(['git','-C',str(source),'show',f'{commit}:{path}']).stdout
            for path in ['CHANGELOG.md']+sorted(path for path in fragments if path.endswith('.breaking.md'))]


def rename_history(source,commit):
    """The schema file OpenTelemetry publishes with the pinned core release, read from the same git objects."""
    version=CORE_TAG.removeprefix('v')
    text=run(['git','-C',str(source),'show',f'{commit}:schemas/{version}']).stdout
    bun=shutil.which('bun')
    if not bun: raise RuntimeError('bun is required to read the schema file; run mise install.')
    parsed=run([bun,'-e','console.log(JSON.stringify(Bun.YAML.parse(await Bun.stdin.text())))'],input=text)
    schema=json.loads(parsed.stdout)
    if schema.get('file_format')!='1.1.0' or version not in schema['versions']:
        raise RuntimeError(f'schemas/{version} is not the schema file format this generator reads.')
    return schema


def leaf_errors(error):
    for key,value in error.items():
        if key in ('Resolver','FailToResolveDefinition','CompoundError'):
            if isinstance(value,list):
                for item in value: yield from leaf_errors(item)
            else: yield from leaf_errors(value)
        else: yield key,value


def migration_diagnostic(kind, value, workspace):
    # These are immutable, known v1/v2 migration issues in Weaver 0.29 and the
    # pinned dependencies. Validation of the normalized result remains strict.
    if kind == 'V1DependencyUsesV1Path':
        # Core v1.45.0 is still a mixed v1/v2 upstream tree; Weaver 0.29 notes this explicitly.
        return CORE_COMMIT == 'fb30ca17193b551473b1f43c315482918ab6987c' and value.get('format') == 'Mixed' and value.get('schema_url') == 'https://opentelemetry.io/schemas/' + CORE_TAG.removeprefix('v')
    if kind == 'UnstableFileFormat':
        return value.get('file_format') == 'definition/2' and str(workspace) in value.get('provenance','')
    if kind == 'DeprecatedIncludeUnreferencedWarning':
        return True
    if kind == 'MissingManifestFileFormat':
        return value.get('expected_format') == 'definition_manifest/2.0' and any(value.get('path','').endswith('/'+p+'/model/manifest.yaml') for p in ('core','genai'))
    if kind == 'MissingRequirementLevelWarning':
        group=value.get('group_id')
        if group in CORE_GROUPS_WITHOUT_REQUIREMENT_LEVEL:
            # Core v1.45.0 moved these signals to the v2 syntax without a signal requirement level.
            # Accept them only for that exact commit and the exact authored file.
            authored=Path(workspace)/'core/model'/CORE_GROUPS_WITHOUT_REQUIREMENT_LEVEL[group]
            return CORE_COMMIT == 'fb30ca17193b551473b1f43c315482918ab6987c' and value.get('path_or_url') in (str(authored),str(authored.resolve()))
        if group in ('span.a2a.client','span.a2a.server'):
            # This immutable GenAI revision omits the signal requirement level.
            # Do not accept this exception for arbitrary revisions or source files.
            authored=Path(workspace)/'genai/model/a2a/spans.yaml'
            return GENAI_COMMIT == 'c88deb2806025eff4778cf9e5ab09994072f0c47' and value.get('path_or_url') in (str(authored),str(authored.resolve()))
        return group in ('span.gen_ai.fetch_response.client','entity.gen_ai.main_agent','metric.gen_ai.invoke_agent.inference_calls','metric.gen_ai.invoke_agent.tool_calls') and '/genai/model/' in value.get('path_or_url','')
    if kind == 'InvalidAttributeWarning':
        if value.get('attribute_id') in ('faas.invocation_id','faas.time') and value.get('group_id') == 'registry.faas.deprecated' and value.get('error') == 'Missing stability field.':
            # Core v1.45.0 deprecates these two keys without a stability field.
            authored=Path(workspace)/'core/model/faas/deprecated/registry-deprecated.yaml'
            return CORE_COMMIT == 'fb30ca17193b551473b1f43c315482918ab6987c' and value.get('path_or_url') in (str(authored),str(authored.resolve()))
        return value.get('attribute_id') == 'gen_ai.main_agent.id' and value.get('group_id') == 'entity.gen_ai.main_agent' and value.get('error') == "Identity attributes are always required. Setting 'requirement_level' on an identity attribute is deprecated and has no effect." and '/genai/model/' in value.get('path_or_url','')
    if kind == 'DuplicateAttributeId':
        # The GenAI v2 files retain excluded legacy definitions beside their
        # replacements. The materializer selects only nonexcluded definitions.
        groups=set(value.get('group_ids',[]))
        known_pairs={
            'registry.gen_ai':'gen-ai/registry.yaml',
            'registry.mcp':'mcp/registry.yaml',
            'registry.aws.bedrock':'aws-bedrock/registry.yaml',
            'registry.openai':'openai/registry.yaml',
        }
        for legacy,relative in known_pairs.items():
            authored=Path(workspace)/'genai/model'/relative
            # Accept the spelled and OS-canonical path only; never a suffix
            # that an authored Nami file could accidentally share.
            for path in (authored,authored.resolve()):
                generated='registry.'+str(path.with_suffix('')).lstrip('/').replace('/','.')
                if groups=={legacy,generated}:
                    return True
        return False
    return False



def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true', help='regenerate in a temporary directory and compare without editing tracked outputs')
    args=parser.parse_args()
    weaver=os.environ.get('WEAVER') or shutil.which('weaver')
    if not weaver:
        candidates=[Path.home()/f'.local/share/mise/installs/github-open-telemetry-weaver/{WEAVER_VERSION}/weaver']
        weaver=next((str(p) for p in candidates if p.is_file()),None)
    if not weaver: raise RuntimeError(f'Weaver {WEAVER_VERSION} is required; run mise install.')
    version=run([weaver,'--version']).stdout.strip()
    if version != 'weaver '+WEAVER_VERSION: raise RuntimeError('Expected weaver '+WEAVER_VERSION+', got '+version)
    manifest=(ROOT/'registry/source/manifest.yaml').read_text()
    expected=GENAI_URL+'@'+GENAI_COMMIT+'[model]'
    paths=re.findall(r'^\s*registry_path:\s*(\S+)\s*$',manifest,re.M)
    if paths != [expected]:
        raise RuntimeError('Registry dependencies must match the current pinned GenAI commit; core is transitive.')
    changelog=(ROOT/'registry/CHANGELOG.md').read_text()
    current_release=changelog.split('\n## ',1)[-1].split('\n## ',1)[0]
    if CORE_COMMIT not in current_release or GENAI_COMMIT not in current_release or f'Weaver: `{WEAVER_VERSION}`' not in current_release:
        raise RuntimeError('The current registry CHANGELOG entry must record both exact pinned commits and the Weaver version.')
    cache=ROOT/'artifacts/registry-source-cache'
    with tempfile.TemporaryDirectory(prefix='nami-registry-') as temp:
        temp=Path(temp)
        core,core_source=pinned_model(CORE_URL,CORE_COMMIT,'semantic-conventions',cache,temp/'core')
        genai,genai_source=pinned_model(GENAI_URL,GENAI_COMMIT,'semantic-conventions-genai',cache,temp/'genai')
        genai_manifest=(temp/'genai/model/manifest.yaml').read_text()
        if CORE_URL+'@'+CORE_TAG+'[model]' not in genai_manifest:
            raise RuntimeError('The pinned GenAI registry no longer refers to the expected core '+CORE_TAG+'.')
        authoring=temp/'nami';shutil.copytree(ROOT/'registry/source',authoring,ignore=shutil.ignore_patterns('__pycache__'))
        # Redirect exact pinned source paths only inside this disposable copy.
        replacements={CORE_URL+'@'+CORE_TAG+'[model]':str(temp/'core/model'),GENAI_URL+'@'+GENAI_COMMIT+'[model]':str(temp/'genai/model')}
        for path in (authoring/'manifest.yaml',temp/'genai/model/manifest.yaml'):
            text=path.read_text()
            for before,after in replacements.items():text=text.replace(before,after)
            path.write_text(text)
        raw=temp/'raw.json'
        resolved=subprocess.run([weaver,'registry','resolve','--v2','--include-unreferenced','-r',str(authoring),'-p',str(ROOT/'registry/policies'),'-f','json','-o',str(raw),'--diagnostic-format','json'],cwd=ROOT,text=True,capture_output=True)
        diagnostics=[]
        pos=resolved.stderr.find('[\n')
        if pos>=0: diagnostics,_=json.JSONDecoder().raw_decode(resolved.stderr[pos:])
        if resolved.returncode not in (0,1):
            raise RuntimeError('Weaver ended abnormally:\n'+resolved.stderr)
        if resolved.returncode and not diagnostics:
            raise RuntimeError('Weaver failed without structured diagnostics:\n'+resolved.stderr)
        for diagnostic in diagnostics:
            for kind,value in leaf_errors(diagnostic['error']):
                if not migration_diagnostic(kind,value,temp):
                    raise RuntimeError('Registry diagnostic is not an approved immutable format migration: '+json.dumps(diagnostic))
        if not raw.exists():raise RuntimeError('Weaver did not resolve the registry:\n'+resolved.stderr)
        source=json.loads(raw.read_text());normalized=materialize(source)
        materialized=temp/'materialized';materialized.mkdir()
        (materialized/'resolved.json').write_text(json.dumps(normalized,ensure_ascii=False,sort_keys=True,indent=2)+'\n')
        (materialized/'manifest.yaml').write_text('file_format: manifest/2.0\nschema_url: '+normalized['schema_url']+'\nstability: development\nresolved_registry_uri: resolved.json\n')
        run([weaver,'--future','registry','check','--v2','-r',str(materialized),'-p',str(ROOT/'registry/policies')])
        (materialized/'source-pins.json').write_text(json.dumps({'core':core,'genai':genai,'weaver':WEAVER_VERSION},sort_keys=True,indent=2)+'\n')
        # Publish the checked self-contained schema at the canonical registry root.
        # Source authoring remains below source/ and is not loaded by this manifest.
        for name in ('manifest.yaml','resolved.json','source-pins.json'):
            expected_bytes=(materialized/name).read_bytes()
            canonical=ROOT/'registry'/name
            if args.check:
                if not canonical.is_file() or canonical.read_bytes()!=expected_bytes:
                    raise RuntimeError('Canonical registry differs; run registry/generate.sh: '+str(canonical))
            else:
                canonical.write_bytes(expected_bytes)
        run([weaver,'--future','registry','check','--v2','-r',str(ROOT/'registry'),'-p',str(ROOT/'registry/policies')])
        if not args.check: record_registry_diff(weaver,{'core':core,'genai':genai},temp)
        # Every attribute records the schema it came from; the schema constants of the generated
        # catalog are taken from those records, so a move of a pinned registry moves them too.
        sources={v.get('annotations',{}).get('nami.source_schema') for v in normalized['attribute_catalog']}
        core_schemas=sorted(s for s in sources if s and re.fullmatch(r'https://opentelemetry\.io/schemas/\d+\.\d+\.\d+',s))
        # GenAI renamed its schema URL from gen-ai-dev/... to semconv-genai-dev/... (GenAI #733, #742),
        # so the expected URL is the one the pinned GenAI manifest declares, not a prefix.
        genai_schema_url=re.search(r'^schema_url:\s*(\S+)\s*$',genai_manifest,re.M).group(1)
        genai_schemas=sorted(s for s in sources if s==genai_schema_url)
        if core_schemas!=['https://opentelemetry.io/schemas/'+CORE_TAG.removeprefix('v')] or len(genai_schemas)!=1:
            raise RuntimeError('Unexpected source schemas in the resolved catalog: '+json.dumps(sorted(s for s in sources if s)))
        states={
            'core':{'version':CORE_TAG.removeprefix('v'),'commit':core,'as_of':commit_date(core_source,core)},
            'genai':{'version':genai_schemas[0].rsplit('/',1)[-1],'commit':genai,'as_of':commit_date(genai_source,genai)}}
        if not args.check: record_removed_names(normalized,source,{'core':core,'genai':genai},states,{'core':core_source,'genai':genai_source})
        names=conventions.build(source,normalized,rename_history(core_source,core),json.loads(REMOVED.read_text()),
                                genai_changelog(genai_source,genai),states,
                                {core_schemas[0]:'core',genai_schemas[0]:'genai',normalized['schema_url']:'nami'})
        destinations=[('csharp','internal/nami.semconv/Generated'),('markdown','docs/semconv')]
        for target,destination in destinations:
            output=temp/target
            run([weaver,'registry','generate','--v2','-r',str(materialized),'-p',str(ROOT/'registry/policies'),'-t',str(ROOT/'templates/registry'),'-D','core_commit='+core,'-D','genai_commit='+genai,'-D','core_schema_url='+core_schemas[0],'-D','genai_schema_url='+genai_schemas[0],'-D','weaver_version='+WEAVER_VERSION,target,str(output)])
            actual=ROOT/destination
            files={p.relative_to(output):p.read_bytes() for p in output.rglob('*') if p.is_file()}
            if target == 'csharp':
                attributes=[normalized['attribute_catalog'][i] for i in normalized['registry']['attributes']]
                counts={}
                for kind in ('attributes','metrics','spans','events','entities'):
                    values=attributes if kind=='attributes' else normalized['registry'][kind]
                    counts[kind]={'total':len(values),'stable':sum(v.get('stability')=='stable' and not v.get('deprecated') for v in values)}
                    shapes=normalized.get('refinements',{}).get(kind,[])
                    counts[kind]['stable_refinements']=sum(v.get('stability')=='stable' and not v.get('deprecated') for v in shapes)
                inventory={'core_commit':core,'genai_commit':genai,'weaver':WEAVER_VERSION,'schema_url':normalized['schema_url'],'counts':counts,'attributes':[{'key':v['key'],'stability':v.get('stability'),'deprecated':v.get('deprecated'),'source_schema':v.get('annotations',{}).get('nami.source_schema')} for v in attributes]}
                files[Path('registry-inventory.json')]=(json.dumps(inventory,sort_keys=True,ensure_ascii=False,indent=2)+'\n').encode()
                files[Path('conventions.json')]=conventions.render(states,names).encode()
            if args.check:
                differences=[str(actual/name) for name,data in files.items() if not (actual/name).exists() or (actual/name).read_bytes()!=data]
                existing={p.relative_to(actual) for p in actual.rglob('*') if p.is_file()} if actual.exists() else set()
                differences += [str(actual/name)+' (stale)' for name in existing-files.keys()]
                if differences: raise RuntimeError('Generated files differ; run registry/generate.sh:\n'+'\n'.join(differences))
            else:
                actual.mkdir(parents=True,exist_ok=True)
                for name,data in files.items():
                    path=actual/name;path.parent.mkdir(parents=True,exist_ok=True);path.write_bytes(data)
                for path in actual.rglob('*'):
                    if path.is_file() and path.relative_to(actual) not in files:path.unlink()
        print(f'Registry verified; core={core}, genai={genai}; {len(diagnostics)} known format migration diagnostics; generated outputs '+('match.' if args.check else 'updated.'))

# Weaver's diff groups, named as the CHANGELOG names them, and its change types in a fixed order.
DIFF_GROUPS=(('registry_attributes','attributes'),('metrics','metrics'),('spans','spans'),('events','events'),('resources','entities'),('attribute_groups','attribute groups'))
DIFF_TYPES=('added','renamed','deprecated','obsoleted','uncategorized','removed')

def diff_summary(changes):
    unknown=sorted(set(changes)-{key for key,_ in DIFF_GROUPS})
    if unknown: raise RuntimeError('weaver registry diff reported unknown change groups: '+', '.join(unknown))
    parts,unchanged=[],[]
    for key,name in DIFF_GROUPS:
        counts={}
        for change in changes.get(key) or []:
            kind=change.get('type','changed');counts[kind]=counts.get(kind,0)+1
        order=sorted(counts,key=lambda kind:(DIFF_TYPES.index(kind) if kind in DIFF_TYPES else len(DIFF_TYPES),kind))
        if counts: parts.append(name+' '+', '.join(f'{counts[kind]} {kind}' for kind in order))
        else: unchanged.append(name)
    if not parts: return '0 changes'
    return '; '.join(parts)+('; unchanged: '+', '.join(unchanged) if unchanged else '')

def upstream_subjects(checkouts,before,after,source,name):
    """The subjects of the upstream commits in a pin move that name the name. The registry may say nothing about a
    removal that its commit explains; a cache without the history between the pins has none to offer."""
    log=subprocess.run(['git','-C',str(checkouts[source]),'log','--format=%h %s',f'{before[source]}..{after[source]}','--','model'],capture_output=True,text=True)
    return [line for line in log.stdout.splitlines() if re.search(rf'(?<![\w.]){re.escape(name)}(?![\w.])',line)] if not log.returncode else []

def record_removed_names(normalized,raw,pins,states,checkouts):
    """When a pin moved against HEAD, remember the names that went without a declared successor. The registry itself
    forgets them, and an agent that still knows one would otherwise only hear that nami has never seen it."""
    head=subprocess.run(['git','-C',str(ROOT),'show','HEAD:registry/source-pins.json'],capture_output=True,text=True)
    if head.returncode: return
    before={k:json.loads(head.stdout).get(k) for k in pins}
    if before==pins: return
    registry=json.loads(run(['git','-C',str(ROOT),'show','HEAD:registry/resolved.json']).stdout)
    known=json.loads(REMOVED.read_text())
    known+=conventions.vanished(registry,normalized,raw,before,states,known,
                                lambda source,name:upstream_subjects(checkouts,before,pins,source,name))
    REMOVED.write_text(json.dumps(sorted(known,key=lambda gone:(gone['name'],gone['kind'])),ensure_ascii=False,indent=2)+'\n')

def record_registry_diff(weaver,pins,temp):
    """When a pin moved against HEAD, write `weaver registry diff` against HEAD's registry into the
    current CHANGELOG entry, compared with the previous entry's version. An unmoved pin leaves the
    entry as it is, so a second run after the commit keeps the summary of the move."""
    head=subprocess.run(['git','-C',str(ROOT),'show','HEAD:registry/source-pins.json'],capture_output=True,text=True)
    if head.returncode: return
    if {k:json.loads(head.stdout).get(k) for k in pins}==pins: return
    baseline=temp/'baseline';baseline.mkdir()
    archive=subprocess.run(['git','-C',str(ROOT),'archive','HEAD','registry'],check=True,capture_output=True).stdout
    with tarfile.open(fileobj=io.BytesIO(archive)) as tar: tar.extractall(baseline,filter='data')
    diff=run([weaver,'--future','registry','diff','--v2','-r',str(ROOT/'registry'),'--baseline-registry',str(baseline/'registry'),'--diff-format','json'])
    summary=diff_summary(json.loads(diff.stdout)['changes'])
    path=ROOT/'registry/CHANGELOG.md';text=path.read_text()
    head_text,_,rest=text.partition('\n## ');current,sep,older=rest.partition('\n## ')
    previous=re.match(r'(\d+\.\d+\.\d+)',older)
    if not previous: raise RuntimeError('The CHANGELOG needs a previous entry to name the diff baseline.')
    line=textwrap.fill(f'- `weaver registry diff` against {previous.group(1)}: {summary}.',width=100,subsequent_indent='  ',break_long_words=False,break_on_hyphens=False)
    existing=re.compile(r'^- `weaver registry diff` against [^\n]*(?:\n  [^\n]*)*',re.M)
    if existing.search(current): current=existing.sub(lambda _:line,current,count=1)
    else:
        weaver_line=re.search(r'^- Weaver: [^\n]*(?:\n  [^\n]*)*',current,re.M)
        if not weaver_line: raise RuntimeError('The current CHANGELOG entry needs a "- Weaver:" line to place the diff after.')
        current=current[:weaver_line.end()]+'\n'+line+current[weaver_line.end():]
    path.write_text(head_text+'\n## '+current+sep+older)

if __name__=='__main__':
    try:main()
    except (RuntimeError,subprocess.CalledProcessError) as error:
        print(error,file=sys.stderr);sys.exit(1)
