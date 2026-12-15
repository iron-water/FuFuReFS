"""Validate the additional two-host imports and Windows shell diagnostics, separately from LayerPair."""
import argparse
import json
from pathlib import Path
from report import save


def rows(file):
    return [json.loads(s) for s in file.read_text(encoding='utf-8-sig').splitlines() if s]


def compare(base, out):
    pair = base / 'pair'
    extra = pair / 'extra'
    out.mkdir(parents=True, exist_ok=True)
    imports = []
    for file in sorted(extra.glob('verify_*.json')):
        name = file.stem[7:]
        ns = json.loads(file.read_bytes())
        layer = json.loads((extra / f'run_{name}.stdout.json').read_bytes())
        ff = json.loads((extra / f'ff-{name}.json').read_bytes())
        if (not ff['verified'] or ff['digest'] != ns['input_sha256'] or name != ff['group'] or
                ns['status'] != 'PASS' or layer['status'] != 'COMPLETE' or ns['root'] != layer['root'] or
                ns['paths'] != layer['entries'] or ff['entries'] + 1 != layer['entries'] or
                ns['discovered_files'] != ff['files'] or ns['manifest_bytes'] != ff['bytes']):
            raise ValueError(f'Invalid import {name}')
        a, b = layer['operation_ns'] / 1e6, ff['operation_ms']
        imports.append(dict(group=name, files=ff['files'], bytes=ff['bytes'], sha256=ff['digest'],
                            layer_sampled_files=ns['sampled_files'], layer_sampled_bytes=ns['sampled_bytes'],
                            layer_ms=a, fufu_ms=b, ratio=b/a))
    if len(imports) != 14:
        raise ValueError('Expected fourteen extra imports')
    official = {(r['case'], r['size']): r for r in rows(pair / 'fufu.jsonl')}
    startup = rows(base / 'startups-final.jsonl')
    if not all(r['verified'] for r in startup):
        raise ValueError('Shell probe failed')
    by_case, cycles = [], []
    for file in [base / 'pwsh.jsonl', *sorted(base.glob('loop-*.jsonl'))]:
        received = rows(file)
        if len(received) != (20 if file.name == 'pwsh.jsonl' else 1):
            raise ValueError(f'Unexpected case count in {file.name}')
        for wrapped in received:
            r = wrapped['result']
            key = (r['case'], r['size'])
            ref = official[key]
            if (not r['verified'] or not r['ok'] or not ref['verified'] or not ref['ok'] or
                    r['before'] != ref['before'] or r['after'] != ref['after'] or len(r['cycles']) != len(ref['cycles'])):
                raise ValueError(f'Unexpected output for {key}')
            common = dict(run=file.stem, shell=wrapped['shell'], session=wrapped['session'], case=key[0], size=key[1])
            by_case.append(dict(**common, iterations=len(r['cycles']), open_ms=r['mount_ms'], exec_ms=r['exec_ms'],
                                commit_ms=r['commit_ms'], close_ms=r['unmount_ms'], fresh_bash_exec_ms=ref['exec_ms'],
                                after=r['after']))
            for step, baseline in zip(r['cycles'], ref['cycles']):
                if step['cycle'] != baseline['cycle']:
                    raise ValueError('Missing cycle')
                cycles.append(dict(**common, cycle=step['cycle'], exec_ms=step['exec_ms'], commit_ms=step['commit_ms'],
                                   fresh_bash_exec_ms=baseline['exec_ms']))
    save(out / 'imports.csv', imports)
    save(out / 'shell-start.csv', startup)
    save(out / 'shell-cases.csv', by_case)
    save(out / 'shell-cycles.csv', cycles)
    print(len(imports), 'extra imports,', len(startup), 'starts,', len(by_case), 'shell cases,', len(cycles), 'cycles')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('base', type=Path)
    parser.add_argument('out', type=Path)
    args = parser.parse_args()
    compare(args.base, args.out)
