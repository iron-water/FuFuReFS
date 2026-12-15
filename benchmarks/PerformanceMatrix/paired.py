"""Pool only the fixed paired suite. Use per-row paired ratios before the geometric mean."""
import argparse
from collections import Counter
import csv
import json
from pathlib import Path
from statistics import geometric_mean, median
from report import save


def combine(out, directories):
    out.mkdir(parents=True, exist_ok=True)
    runs = []
    for name in ['paired', 'init', 'commits', 'cycles', 'summary']:
        combined = []
        for round_, folder in enumerate(directories, 1):
            with (folder / (name + '.csv')).open(encoding='utf-8-sig') as file:
                rows = list(csv.DictReader(file))
            combined.extend(dict(round=round_, **row) for row in rows)
            if name == 'paired':
                run = {(r['case'], r['size']): r for r in rows}
                if len(run) != 27 or len(rows) != 27 or (runs and run.keys() != runs[0].keys()):
                    raise ValueError('Nonmatching paired suite')
                runs.append(run)
                print(round_, Counter(r['faster'] for r in rows))
        save(out / (name + '.csv'), combined)
    stats = []
    for key in runs[0]:
        pairs = [r[key] for r in runs]
        def times(side, scope):
            for pair in pairs:
                def stage(name):
                    return float(pair[f'{side}_{name}_ms'])
                value = stage('total')
                if scope == 'lifecycle':
                    value -= stage('exec')
                if scope == 'with_prep':
                    value += stage('prep')
                yield value
        for scope in (['read'] if key[0] == 'FR1' else ['total', 'lifecycle', 'with_prep']):
            layer = list(times('layer', scope))
            fufu = list(times('fufu', scope))
            ratios = [f/l for f, l in zip(fufu, layer, strict=True)]
            stats.append(dict(case=key[0], size=key[1], scope=scope, n=len(pairs), layer_median_ms=median(layer),
                              fufu_median_ms=median(fufu), ratio=median(ratios), low=min(ratios), high=max(ratios),
                              consistent='FuFuReFS' if max(ratios) < 1 else 'LayerFS' if min(ratios) > 1 else 'mixed'))
    save(out / 'medians.csv', stats)
    for scope in ['total', 'lifecycle', 'with_prep', 'read']:
        scoped = [r for r in stats if r['scope'] == scope]
        print(scope, geometric_mean(r['ratio'] for r in scoped), sum(r['ratio'] < 1 for r in scoped),
              Counter(r['consistent'] for r in scoped))


def read_ahead(base, out):
    rows = []
    for file in sorted(base.glob('ahead-*.jsonl')):
        for line in file.read_text(encoding='utf-8-sig').splitlines():
            r = json.loads(line)
            if not (r['verified'] and r['ok']):
                raise ValueError(file)
            phases = {k: r[k + '_ms'] for k in ['mount', 'exec', 'commit', 'unmount']}
            rows.append(dict(run=file.stem, case=r['case'], size=r['size'], budget=r['read_ahead_budget'],
                             read_bytes=sum(p['read_ahead_bytes'] for p in r['phases'] if p['phase'] == 'Apply'),
                             **phases, total=sum(phases.values())))
    save(out / 'read-ahead.csv', rows)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('out', type=Path)
    parser.add_argument('directories', type=Path, nargs='+')
    parser.add_argument('--ahead', type=Path)
    args = parser.parse_args()
    combine(args.out, args.directories)
    if args.ahead:
        read_ahead(args.ahead, args.out)
