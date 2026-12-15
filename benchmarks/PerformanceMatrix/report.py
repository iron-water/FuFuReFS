"""Convert the case receipts into operation samples, phase counters and process totals."""
import argparse
import csv
import json
import math
from pathlib import Path
from statistics import median


def save(path, rows):
    if not rows:
        return
    fields = dict.fromkeys(key for row in rows for key in row)
    with path.open('x', newline='', encoding='utf-8') as file:
        writer = csv.DictWriter(file, fields, lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)


def expand(paths, out):
    runs, samples, phases, workers, stats = [], [], [], [], []
    seen, builds, inputs = set(), {}, {}
    for path in paths:
        for line in path.read_text(encoding='utf-8-sig').splitlines():
            job = json.loads(line)
            key = job['id']
            if key in seen or job['code'] or not job['data']['verified']:
                raise ValueError(f'failed or duplicate case {key}')
            seen.add(key)
            for name, digest in job['binaries'].items():
                if builds.setdefault(name, digest) != digest:
                    raise ValueError(f'Mixed build of {name}')
            data = job['data']
            signature = tuple(data[k] for k in ('files', 'size', 'shape'))
            if inputs.setdefault(signature, data['input']) != data['input']:
                raise ValueError(f'Changed input for {signature}')
            row = dict(id=key, group=job['group'], process_ms=job['process_ms'])
            row.update({k: v for k, v in data.items() if k not in ('setup', 'rows')})
            runs.append(row)
            timings = {}
            count = 0
            for op in [dict(setup=data['setup']), *data['rows']]:
                r = op.get('r', -1)
                for section in ('setup', 'phases', 'write'):
                    for phase in op.get(section, []):
                        phases.append(dict(id=key, r=r, section=section, **phase))
                if 'setup' in op:
                    continue
                sample = dict(id=key, r=r)
                sample.update({k: v for k, v in op.items() if not isinstance(v, (list, dict))})
                if r >= 0:
                    count += 1
                    for field in ('open', 'edit', 'sync', 'commit', 'publish', 'close', 'load', 'hash', 'read'):
                        if field in op:
                            timings.setdefault(field, []).append(op[field])
                if data['scenario'] == 'fleet':
                    if len(op['delivered']) != data['lanes'] or max(op['delivered']) > op['open'] + 0.01:
                        raise ValueError(f'Bad delivery timings in {key}')
                    sample['delivered_per_second'] = round(1000 * data['lanes'] / op['open'], 3)
                    for lane, elapsed in enumerate(op['delivered']):
                        workers.append(dict(id=key, r=r, lane=lane, delivered_ms=elapsed))
                if data['scenario'] == 'clone':
                    # The first edit of an empty file creates one byte. Later rounds clone that state.
                    source_bytes = data['files'] * data['size'] if data['size'] else (data['dirty'] if r else 0)
                    if op['ClonedBytes'] + op['CopiedBytes'] != source_bytes:
                        raise ValueError(f'Clone byte count mismatch in {key}')
                    if op['sync_cloned'] + op['sync_copied'] != data['dirty'] * max(1, data['size']):
                        raise ValueError(f'Sync byte count mismatch in {key}')
                    sample.update({'core_' + k: v for k, v in op['Timings'].items()})
                    if data['mode'] == 'PhysicalCopy' and op['ClonedBytes']:
                        raise ValueError(f'Unexpected clone in {key}')
                samples.append(sample)
            if count != data['rounds']:
                raise ValueError(f'Incomplete samples in {key}')
            for field, values in timings.items():
                if not all(math.isfinite(n) and n >= 0 for n in values):
                    raise ValueError(f'Invalid time in {key}')
                n = len(values)
                stats.append(dict(id=key, metric=field, n=n, first=values[0], median=median(values),
                                  later_median=median(values[1:]) if n > 1 else None,
                                  p95=sorted(values)[math.ceil(.95*n)-1] if n >= 20 else None, maximum=max(values)))
    out.mkdir(parents=True, exist_ok=True)
    save(out / 'cases.csv', runs)
    save(out / 'samples.csv', samples)
    save(out / 'phases.csv', phases)
    save(out / 'deliveries.csv', workers)
    save(out / 'stats.csv', stats)
    save(out / 'binaries.csv', [dict(file=k, sha256=v) for k, v in sorted(builds.items())])
    print(len(runs), 'cases,', sum(r['r'] >= 0 for r in samples), 'rounds,', len(workers), 'deliveries')


if __name__ == '__main__':
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('out', type=Path)
    cli.add_argument('files', type=Path, nargs='+')
    args = cli.parse_args()
    expand(args.files, args.out)
