"""Check the two receipts and compute comparable timings, keeping every selected row."""
import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
from statistics import median


def require(ok, msg):
    if not ok:
        raise ValueError(msg)


def lines(path):
    return [json.loads(s) for s in path.read_text(encoding='utf-8-sig').splitlines() if s]


def write(path, rows):
    with path.open('w', encoding='utf-8', newline='') as out:
        table = csv.DictWriter(out, list(rows[0]), lineterminator='\n')
        table.writeheader()
        table.writerows(rows)


def imports(base):
    result = []
    for name in ('tiny1k', 'block1k', 'tiny10k'):
        a = json.loads((base / 'native' / f'run_{name}.stdout.json').read_bytes())
        b = json.loads((base / f'ff-{name}.json').read_bytes())
        ns = json.loads((base / 'native' / f'verify_{name}.json').read_bytes())
        require(ns['status'] == 'PASS' and ns['root'] == a['root'] and ns['paths'] == a['entries'], name)
        require(ns['discovered_files'] == b['files'] and ns['manifest_bytes'] == b['bytes']
                and ns['input_sha256'] == b['digest'] and ns['sampled_files'] > 0, f'{name} mismatched input')
        require(a['status'] == 'COMPLETE' and a['public_api_call_count'] == a['root_serial'] == 1, name)
        require(b['verified'] and a['entries'] == b['entries'] + 1 and b['group'] == name, name)
        result.append(dict(group=name, files=b['files'], bytes=b['bytes'], input_sha256=b['digest'],
                           layer_bootstrap_ms=a['bootstrap_ns'] / 1e6, layer_init_ms=a['init_ns'] / 1e6,
                           layer_reclaim_ms=a['reclamation_ns'] / 1e6, layer_close_ms=a['close_ns'] / 1e6,
                           layer_operation_ms=a['operation_ns'] / 1e6, fufu_open_ms=b['bootstrap_ms'],
                           fufu_init_ms=b['init_ms'], fufu_operation_ms=b['operation_ms'], layer_root=a['root'],
                           layer_verified_paths=ns['paths'], layer_sampled_files=ns['sampled_files'],
                           layer_sampled_bytes=ns['sampled_bytes']))
    return result


def timing(row):
    if row['case'] == 'FR1':
        require(math.isfinite(row['call_ms']) and row['call_ms'] > 0, 'Invalid direct read timing')
        return [None] * 4 + [row['call_ms']]
    phases = [round(row[k + '_ms'], 6) for k in ('mount', 'exec', 'commit', 'unmount')]
    require(all(math.isfinite(t) and t >= 0 for t in phases), row['case'])
    return phases + [round(sum(phases), 6)]


def check_calls(base):
    calls = lines(base / 'calls.jsonl')
    made, removed = set(), set()
    counts = {}
    for call in calls:
        verb = ' '.join(call['argv'][1:3])
        if call['ok']:
            counts[verb] = counts.get(verb, 0) + 1
        else:
            require(call['key'] == 'cleanup' and verb == 'store remove' and 'InUse' in call['error'], verb)
            continue
        if verb == 'store create':
            made.add(call['argv'][3])
        elif verb == 'store remove':
            removed.add(call['argv'][3])
        elif verb == 'workspace exec':
            require(call['data']['exit_code'] == 0, call['key'])
    require(len(made) == 27 and made == removed, 'Outstanding Store')
    for verb, expected in [('workspace mount', 26), ('workspace exec', 45), ('workspace commit', 45),
                           ('workspace unmount', 26), ('project export', 26), ('file read', 1)]:
        require(counts.get(verb) == expected, f'Unexpected call count for {verb}')
    require((base / 'cleanup.txt').read_text().strip() == 'COMPLETE', 'Upstream cleanup failed')


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('raw', type=Path)
    cli.add_argument('out', type=Path)
    args = cli.parse_args()
    base = args.raw
    plan = (base / 'exchange/plan.json').read_bytes()
    require(hashlib.sha256(plan).hexdigest() == '78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69', 'Input plan changed')
    jobs = json.loads(plan)
    check_calls(base)
    left = lines(base / 'layer.jsonl')
    right = lines(base / 'fufu.jsonl') if (base / 'fufu.jsonl').is_file() else lines(base / 'first.jsonl') + lines(base / 'next.jsonl')
    require(len(left) == len(right) == len(jobs) == 27, 'Missing or duplicate samples')
    rows, cycles, checks = [], [], []
    for job, a, b in zip(jobs, left, right, strict=True):
        key = (job['case'], job['size'])
        for row in (a, b):
            require((row['case'], row['size']) == key and row['verified'] and row['ok'], key)
            require(row['before'] == job['before'], key)
            if job['case'] != 'FR1':
                require(row['after'] == job['after'], key)
        if job['case'] == 'FR1':
            require(a['file_sha256'] and a['file_sha256'] == b['file_sha256'], key)
        checks.append(dict(case=key[0], size=key[1], input_sha256=job['before'], tree_sha256=b['after'],
                           file_sha256=b['file_sha256'], verified='both'))
        data = dict(case=key[0], size=key[1])
        for name, row in (('layer', a), ('fufu', b)):
            data[name + '_prep_ms'] = row['prep_ms']
            for phase, t in zip(('open', 'exec', 'commit', 'close', 'total'), timing(row), strict=True):
                data[f'{name}_{phase}_ms'] = t
        data['fufu_over_layer'] = round(data['fufu_total_ms'] / data['layer_total_ms'], 6)
        if data['fufu_total_ms'] == data['layer_total_ms']:
            data['faster'] = 'tie'
        else:
            data['faster'] = 'LayerFS' if data['fufu_total_ms'] > data['layer_total_ms'] else 'FuFuReFS'
        counters = b['cycles']
        data['fufu_incremental'] = sum(c['incremental'] for c in counters) if counters else None
        data['fufu_hashed'] = sum(c['hashedFiles'] for c in counters) if counters else None
        data['fufu_reused'] = sum(c['reusedHashes'] for c in counters) if counters else None
        data['fufu_changed_paths'] = sum(c['changedPaths'] for c in counters) if counters else None
        rows.append(data)
        if job['case'] == 'W2':
            for x, y in zip(a['cycles'], b['cycles'], strict=True):
                require(x['cycle'] == y['cycle'] == len(cycles) + 1, 'Broken W2 sequence')
                cycles.append(dict(cycle=x['cycle'], layer_exec_ms=x['exec_ms'], layer_commit_ms=x['commit_ms'],
                                   fufu_exec_ms=y['exec_ms'], fufu_commit_ms=y['commit_ms'], incremental=y['incremental'],
                                   hashed=y['hashedFiles'], changed_paths=y['changedPaths'], scanned_dirs=y['scannedDirectories']))
            require(len(cycles) == 20, 'Incomplete W2')
            for s in ('layer', 'fufu'):
                for stage in ('exec_ms', 'commit_ms'):
                    field = f'{s}_{stage}'
                    require(math.isclose(sum(c[field] for c in cycles), data[field]), f'W2 {field}')
    native = imports(base)
    args.out.mkdir(parents=True, exist_ok=True)
    for name, values in [('init', native), ('paired', rows), ('cycles', cycles), ('checks', checks)]:
        write(args.out / f'{name}.csv', values)
    for row in rows:
        print('{case:>3} {size:10} {layer_total_ms:10.3f} {fufu_total_ms:10.3f} {fufu_over_layer:8.3f} {faster}'.format(**row))
    for engine in ('layer', 'fufu'):
        print(engine, 'W2 commit ms, first and median of 2..20', cycles[0][engine + '_commit_ms'],
              median(c[engine + '_commit_ms'] for c in cycles[1:]))
    print('Verified', len(native), 'imports and', len(rows), 'suite cases, including', len(cycles), 'W2 cycles')


if __name__ == '__main__':
    main()
