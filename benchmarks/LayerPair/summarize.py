"""Check the two receipts and compute comparable timings, keeping every selected row."""
import argparse
import csv
import hashlib
import json
import math
from pathlib import Path
from statistics import median

from derived import write_derived


def require(ok, msg):
    if not ok:
        raise ValueError(msg)


def lines(path):
    return [json.loads(s) for s in path.read_text(encoding='utf-8-sig').splitlines() if s]


def write(path, rows, fields=None):
    with path.open('w', encoding='utf-8', newline='') as out:
        table = csv.DictWriter(out, fields or list(rows[0]), lineterminator='\n')
        table.writeheader()
        table.writerows(rows)


def profiles(imports, rows):
    """Keep preparation and pool teardown visible, including warm misses and older cold runs."""
    result = []
    workers = rows[0].get('workers', 0)
    warm = rows[0].get('warm', False)
    require(type(workers) is int and 0 <= workers <= 2**31 - 1 and type(warm) is bool
            and (not warm or workers > 0), 'Invalid worker or warm setting')
    for row in imports + rows:
        require(row.get('workers', 0) == workers, 'Mixed worker settings')
    for row in rows:
        require(row.get('warm', False) is warm, 'Mixed warm settings')
        prime, adopted = row.get('prime_ms', 0), row.get('adopted', 0)
        close = row.get('unmount_ms') or 0
        release = row.get('release_ms', close)
        require(0 <= prime <= row['prep_ms'] and 0 <= release <= close, 'Invalid pool timing')
        require(type(adopted) is int and adopted in (0, 1), 'Invalid adoption count')
        if not warm or row['case'] == 'FR1':
            require(prime == adopted == 0, 'Unexpected warm activity')
        result.append(dict(case=row['case'], size=row['size'], workers=workers, warm=warm,
                           pool_threads=row.get('pool_threads'), read_ahead_budget=row.get('read_ahead_budget', 0),
                           prime_ms=prime, adopted=adopted, release_ms=release, close_ms=close))
    return result


def imports(base, receipts):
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
        receipts.append(b)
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


COMMIT_FIELDS = ('case', 'size', 'cycle', 'stage', 'exec_ms', 'commit_ms', 'checkpoint_ms', 'publish_ms',
                 'incremental', 'journal_records', 'fallback_reason', 'hashed_files', 'reused_hashes',
                 'scanned_directories', 'changed_paths')
PHASE_FIELDS = ('case', 'size', 'operation', 'cycle', 'phase', 'calls', 'wall_ms', 'parallel_worker_ms',
                'hash_ms', 'copy_ms', 'hashed_bytes', 'cloned_bytes', 'copied_bytes', 'reference_limit_fallbacks',
                'read_ahead_bytes', 'journal_records', 'fallback_count', 'fallback_reason')


def fr1_reads(row):
    """Keep the original call distinct from five repeats and two calls in a fresh process."""
    probe = row['fr1']
    limit = probe['cache_entries']
    require(row['case'] == 'FR1' and type(limit) is int and limit >= 0 and len(probe['repeated']) == 5
            and len(probe['reopened']) == 2, 'Invalid FR1 probe')
    digest = row['file_sha256']
    require(isinstance(digest, str) and len(digest) == 64 and all(c in '0123456789abcdef' for c in digest),
            'Invalid FR1 file digest')
    phases = [p for p in row['phases'] if p['operation'] == 'read']
    original = dict(call_ms=row['call_ms'], file_sha256=row['file_sha256'],
                    loads=sum(p['calls'] for p in phases if p['phase'] == 'LoadIndex'),
                    validations=sum(p['calls'] for p in phases if p['phase'] == 'ValidateReadIndex'))
    for process, samples in [('original', [original, *probe['repeated']]), ('reopened', probe['reopened'])]:
        for i, sample in enumerate(samples, 1):
            require(sample['file_sha256'] == row['file_sha256'] and math.isfinite(sample['call_ms'])
                    and sample['call_ms'] >= 0, f'FR1 {process} read {i}: invalid content or duration')
            counts = (sample['loads'], sample['validations'])
            must_load = limit == 0 or (process == 'reopened' and i == 1)
            require(counts == (1, 0) or (not must_load and counts == (0, 1)),
                    f'FR1 {process} read {i}: invalid index counts')
            yield dict(cache_entries=limit, process=process, call=i, call_ms=sample['call_ms'],
                       loads=counts[0], validations=counts[1], file_sha256=sample['file_sha256'])


def diagnostics(out, receipts):
    """Expand FuFuReFS receipts only. Older runs cannot supply the split or Store counters."""
    commits, phases, reads = [], [], []
    seen = set()
    budget = None
    for row in receipts:
        init = 'group' in row
        key = ('Init', row['group']) if init else (row['case'], row['size'])
        require(key not in seen and row['verified'] and (init or row['ok']), f'Bad or duplicate receipt {key}')
        seen.add(key)
        if not init:
            current = row.get('read_ahead_budget', 0)
            require(type(current) is int and 0 <= current <= 2**63 - 1 and (budget is None or current == budget),
                    f'{key}: invalid or mixed read-ahead budget')
            budget = current
        used = 0
        cycles = [] if init else row['cycles']
        expected = 0 if init or key[0] == 'FR1' else 20 if key[0] == 'W2' else 1
        require(len(cycles) == expected, f'{key}: invalid cycle count')
        for i, c in enumerate(cycles, 1):
            require(c['cycle'] == i, f'{key}: invalid cycle order')
            checkpoint, publish = c.get('checkpoint_ms'), c.get('publish_ms')
            if checkpoint is not None or publish is not None:
                # Stopwatch.GetElapsedTime rounds each interval to 100 ns separately.
                require(all(t is not None and math.isfinite(t) and t >= 0 for t in (checkpoint, publish))
                        and math.isclose(checkpoint + publish, c['commit_ms'], abs_tol=0.00011),
                        f'{key} cycle {i}: invalid Checkpoint/Publish split')
            commits.append(dict(case=key[0], size=key[1], cycle=i, stage='first' if i == 1 else 'subsequent',
                                exec_ms=c['exec_ms'], commit_ms=c['commit_ms'], checkpoint_ms=checkpoint,
                                publish_ms=publish, incremental=c['incremental'], journal_records=c.get('journalRecords'),
                                fallback_reason=c['fallbackReason'], hashed_files=c['hashedFiles'],
                                reused_hashes=c['reusedHashes'], scanned_directories=c['scannedDirectories'],
                                changed_paths=c['changedPaths']))
        if cycles:
            for field in ('exec_ms', 'commit_ms'):
                require(math.isclose(math.fsum(c[field] for c in cycles), row[field], abs_tol=1e-6),
                        f'{key}: inconsistent {field}')
        for sample in row.get('phases') or []:
            sample = {'read_ahead_bytes': 0, **sample}  # Earlier versions do not read ahead.
            require(set(sample) == set(PHASE_FIELDS[2:]), f'{key}: invalid phase fields')
            require(sample['calls'] > 0 and all(math.isfinite(sample[k]) and sample[k] >= 0
                    for k in PHASE_FIELDS[5:-1]), f'{key}: invalid phase counters')
            prefetched = sample['read_ahead_bytes']
            require(type(prefetched) is int and (not prefetched or (not init and sample['operation'] == 'open'
                    and sample['phase'] == 'Apply')), f'{key}: invalid read-ahead phase')
            used += prefetched
            require(used <= (budget or 0), f'{key}: read-ahead exceeded budget')
            cycle = sample['cycle']
            if sample['operation'] == 'commit':
                require(isinstance(cycle, int) and 1 <= cycle <= expected, f'{key}: invalid phase cycle')
            else:
                require(cycle is None, f'{key}: unexpected phase cycle')
            phases.append(dict(case=key[0], size=key[1], **sample))
        if row.get('fr1') is not None:
            reads.extend(fr1_reads(row))
    require(seen, 'No FuFuReFS receipts')
    out.mkdir(parents=True, exist_ok=True)
    write(out / 'commits.csv', commits, COMMIT_FIELDS)
    write(out / 'phases.csv', phases, PHASE_FIELDS)
    if reads:
        write(out / 'fr1.csv', reads)
    print(f'FuFuReFS diagnostics: {len(commits)} commits, {len(phases)} Store phases')


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    modes = cli.add_mutually_exclusive_group()
    modes.add_argument('--from-csv', action='store_true', help='derive timings from an existing full CSV suite only')
    modes.add_argument('--diagnostics', action='store_true', help='expand local fufu.jsonl and/or ff-*.json without pairing')
    cli.add_argument('raw', type=Path)
    cli.add_argument('out', type=Path)
    args = cli.parse_args()
    base = args.raw
    if args.from_csv:
        for path in write_derived(base, args.out):
            print(path)
        return
    if args.diagnostics:
        receipts = lines(base / 'fufu.jsonl') if (base / 'fufu.jsonl').is_file() else []
        receipts.extend(json.loads(p.read_bytes()) for p in sorted(base.glob('ff-*.json')))
        diagnostics(args.out, receipts)
        return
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
    receipts = []
    native = imports(base, receipts)
    settings = profiles(receipts, right)
    diagnostics(args.out, receipts + right)
    for name, values in [('init', native), ('paired', rows), ('cycles', cycles), ('checks', checks), ('profiles', settings)]:
        write(args.out / f'{name}.csv', values)
    write_derived(args.out, args.out)
    for row in rows:
        print('{case:>3} {size:10} {layer_total_ms:10.3f} {fufu_total_ms:10.3f} {fufu_over_layer:8.3f} {faster}'.format(**row))
    for engine in ('layer', 'fufu'):
        print(engine, 'W2 commit ms, first and median of 2..20', cycles[0][engine + '_commit_ms'],
              median(c[engine + '_commit_ms'] for c in cycles[1:]))
    print('Verified', len(native), 'imports and', len(rows), 'suite cases, including', len(cycles), 'W2 cycles')


if __name__ == '__main__':
    main()
