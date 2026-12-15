"""Compare two complete LayerPair CSV suites, baseline first. Write three new CSV files.

parity.csv covers all 27 cases and three imports. parity-phases.csv covers four
phases per workspace. parity-w2.csv compares cycles 1..20 and medians for 2..20.
A positive gap_ms sets behind. behind_both requires a positive gap in both runs.
A positive fufu_delta_ms sets regressed, independent of LayerFS. These flags use
original timings, including small differences. Two observations do not establish
statistical significance. A zero denominator leaves a phase ratio empty.
"""
import argparse
import csv
from decimal import Decimal
import math
from pathlib import Path
import re
from statistics import median

from derived import PHASES, SIDES, _ms, _paired
from native import GROUPS

# Use the pinned plan order even when the CSV tables are sorted independently.
W2 = ('W2', '20 cycles')
CASES = [
    *((f'T{i}', size) for i in range(1, 7) for size in ('1k', '10k')),
    ('N1', '10k files'), ('N2', '10k files'), ('N3', '50 levels'),
    *((f'E{i}', size) for i in range(1, 6) for size in ('1 MiB', '100 MiB')),
    W2, ('FR1', '10k'),
]
CYCLES = [(str(i),) for i in range(1, 21)]


def _table(source, name, keys, expected, fields):
    path = source / name
    if not path.is_file():
        raise ValueError(f'Missing {path}')
    rows = {}
    with path.open(encoding='utf-8-sig', newline='') as stream:
        reader = csv.DictReader(stream, strict=True)
        columns = reader.fieldnames or []
        missing = set((*keys, *fields)) - set(columns)
        if missing or len(columns) != len(set(columns)):
            raise ValueError(f'{path}: missing columns {sorted(missing)} or duplicate header')
        for row in reader:
            key = tuple(row[k] for k in keys)
            if None in row or None in row.values() or key in rows or key not in expected:
                raise ValueError(f'{path} line {reader.line_num}: malformed, unexpected or duplicate row {key}')
            rows[key] = row
    if len(rows) != len(expected):
        raise ValueError(f'{path}: missing rows {sorted(set(expected) - rows.keys())}')
    return rows


def _digest(row, field, where):
    if not re.fullmatch('[0-9a-f]{64}', row[field]):
        raise ValueError(f'{where}: invalid {field}')
    return row[field]


def _count(row, field, where):
    if not re.fullmatch('[0-9]+', row[field]):
        raise ValueError(f'{where}: invalid {field}')
    return int(row[field])


def _fields(metrics):
    return [f'{side}_{metric}_ms' for side in SIDES for metric in metrics]


def _pair(row, metric, where):
    # Preserve decimal ties when adding W2 durations or subtracting near-equal timings.
    return tuple(Decimal(str(_ms(row, f'{side}_{metric}_ms', where))) for side in SIDES)


def _workspaces(source, signatures, totals, phases):
    keys = ('case', 'size')
    counters = ('fufu_incremental', 'fufu_hashed', 'fufu_reused', 'fufu_changed_paths')
    paired = _table(source, 'paired.csv', keys, CASES,
                    [*_fields(('prep', *PHASES, 'total')), 'fufu_over_layer', 'faster', *counters])
    checks = _table(source, 'checks.csv', keys, CASES,
                    ['input_sha256', 'tree_sha256', 'file_sha256', 'verified'])
    try:
        _paired(paired.values())  # Validate phase sums, FR1 blanks and totals as in summarize --from-csv.
    except ValueError as exc:
        raise ValueError(f'{source}: {exc}') from exc
    for key in CASES:
        check = checks[key]
        where = f'{source / "checks.csv"} {key}'
        result, unused = ('file_sha256', 'tree_sha256') if key[0] == 'FR1' else ('tree_sha256', 'file_sha256')
        if check['verified'] != 'both' or check[unused]:
            raise ValueError(f'{where}: expected verified=both and empty {unused}')
        signatures[key] = {name: _digest(check, name, where) for name in ('input_sha256', result)}

        row = paired[key]
        where = f'{source / "paired.csv"} {key}'
        layer, fufu = _pair(row, 'total', where)
        totals[(*key, 'total')] = layer, fufu
        winner = 'tie' if layer == fufu else 'LayerFS' if layer < fufu else 'FuFuReFS'
        stored_ratio = round(float(fufu) / float(layer), 6)  # Match summarize.py's float rounding.
        if _ms(row, 'fufu_over_layer', where) != stored_ratio or row['faster'] != winner:
            raise ValueError(f'{where}: fufu_over_layer or faster disagrees with totals')
        if key[0] == 'FR1':
            if any(row[k] for k in counters):
                raise ValueError(f'{where}: unexpected FR1 commit counters')
            continue
        for field in counters:
            _count(row, field, where)
        if int(row['fufu_incremental']) > (20 if key == W2 else 1):
            raise ValueError(f'{where}: too many incremental commits')
        for metric in PHASES:
            phases[(*key, metric)] = _pair(row, metric, where)
    return paired[W2]


def _imports(source, signatures, totals):
    groups = _table(source, 'init.csv', ('group',), [(name,) for name, _, _ in GROUPS],
                    ['files', 'bytes', 'input_sha256', 'layer_root', 'layer_verified_paths', 'layer_sampled_files',
                     'layer_sampled_bytes', 'layer_bootstrap_ms', 'layer_reclaim_ms', 'layer_close_ms', 'fufu_open_ms',
                     *_fields(('init', 'operation'))])
    for name, count, size in GROUPS:
        row = groups[name,]
        where = f'{source / "init.csv"} {name}'
        if row['files'] != str(count) or row['bytes'] != str(count * size):
            raise ValueError(f'{where}: wrong files or bytes')
        sampled = _count(row, 'layer_sampled_files', where)
        if (row['layer_verified_paths'] != str(count + count // 100 + 2) or not 0 < sampled <= count
                or row['layer_sampled_bytes'] != str(sampled * size)):
            raise ValueError(f'{where}: inconsistent verification counts')
        signatures['Init', name] = {k: _digest(row, k, where) for k in ('input_sha256', 'layer_root')}
        for field in row:
            if field.endswith('_ms'):
                _ms(row, field, where)
        values = _pair(row, 'operation', where)
        if min(values) <= 0:
            raise ValueError(f'{where}: expected positive operation times')
        # The native timer covers all four phases plus small gaps between them.
        native_phases = math.fsum(float(row[f'layer_{phase}_ms']) for phase in ('bootstrap', 'init', 'reclaim', 'close'))
        if native_phases > float(values[0]) + 1e-6:
            raise ValueError(f'{where}: LayerFS import phases exceed operation time')
        # Program.cs measures both parts and their sum with separate 100 ns rounding.
        if not math.isclose(float(row['fufu_open_ms']) + float(row['fufu_init_ms']), values[1], abs_tol=0.00011):
            raise ValueError(f'{where}: fufu_operation_ms differs from open plus init')
        totals['Init', name, 'operation'] = values


def _cycles(source, phases, w2):
    counters = ('hashed', 'changed_paths', 'scanned_dirs')
    rows = _table(source, 'cycles.csv', ('cycle',), CYCLES, [*_fields(('exec', 'commit')), 'incremental', *counters])
    if list(rows) != CYCLES:
        raise ValueError(f'{source / "cycles.csv"}: expected W2 cycles 1..20 in order')
    result = {}
    for (cycle,), row in rows.items():
        where = f'{source / "cycles.csv"} cycle {cycle}'
        for field in counters:
            _count(row, field, where)
        if row['incremental'] not in ('True', 'False'):
            raise ValueError(f'{where}: invalid incremental')
        execute = result['exec', cycle] = _pair(row, 'exec', where)
        commit = result['commit', cycle] = _pair(row, 'commit', where)
        result['exec_commit', cycle] = tuple(a + b for a, b in zip(execute, commit))
    for field in ('incremental', 'hashed', 'changed_paths'):
        actual = sum(r[field] == 'True' if field == 'incremental' else int(r[field]) for r in rows.values())
        if actual != int(w2[f'fufu_{field}']):
            raise ValueError(f'{source / "cycles.csv"}: W2 {field} differs from paired.csv')
    for metric in ('exec', 'commit', 'exec_commit'):
        values = [result[metric, cycle] for (cycle,) in CYCLES]
        if metric != 'exec_commit':
            for side, series, total in zip(SIDES, zip(*values), phases[(*W2, metric)]):
                if not math.isclose(math.fsum(series), total, abs_tol=1e-6):
                    raise ValueError(f'{source / "cycles.csv"}: {side}_{metric}_ms differs from W2 sum')
        # Add inside each cycle before taking the median. Cycle 1 is reported separately.
        result[metric, 'median 2..20'] = tuple(map(median, zip(*values[1:])))
    return {(*W2, *key): value for key, value in result.items()}


def _load(source):
    signatures, totals, phases = {}, {}, {}
    w2 = _workspaces(source, signatures, totals, phases)
    _imports(source, signatures, totals)
    return signatures, {'parity.csv': totals, 'parity-phases.csv': phases,
                        'parity-w2.csv': _cycles(source, phases, w2)}


def _compare(key, base, current):
    def ratio(numerator, denominator):
        if denominator == 0:
            return None
        value = float(numerator / denominator)
        if not math.isfinite(value) or (numerator and not value):
            raise ValueError(f'{key}: ratio out of range')
        return value

    old_layer, old_fufu = base
    layer, fufu = current
    return dict(case=key[0], size=key[1], metric=key[2], cycle=key[3] if len(key) == 4 else '',
                base_layer_ms=old_layer, base_fufu_ms=old_fufu, base_fufu_over_layer=ratio(old_fufu, old_layer),
                base_gap_ms=old_fufu - old_layer, layer_ms=layer, fufu_ms=fufu, fufu_over_layer=ratio(fufu, layer),
                gap_ms=fufu - layer, behind=fufu > layer, behind_both=fufu > layer and old_fufu > old_layer,
                fufu_delta_ms=fufu - old_fufu, fufu_over_base=ratio(fufu, old_fufu), regressed=fufu > old_fufu)


def write_parity(baseline: Path, candidate: Path, out: Path):
    """Check all four source tables in both runs before creating any output."""
    old_checks, old = _load(baseline)
    checks, current = _load(candidate)
    for key, fields in old_checks.items():
        for field, digest in fields.items():
            if checks[key][field] != digest:
                raise ValueError(f'{key}: {field} differs between runs')
    reports = {name: [_compare(key, old[name][key], pair) for key, pair in rows.items()]
               for name, rows in current.items()}
    if out.resolve() in (baseline.resolve(), candidate.resolve()) or any((out / name).exists() for name in reports):
        raise ValueError(f'Choose a separate output directory without existing parity reports: {out}')
    out.mkdir(parents=True, exist_ok=True)
    for name, rows in reports.items():
        with (out / name).open('x', encoding='utf-8', newline='') as stream:
            writer = csv.DictWriter(stream, rows[0].keys(), lineterminator='\n')
            writer.writeheader()
            writer.writerows(rows)
    return reports


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('baseline', type=Path)
    cli.add_argument('candidate', type=Path)
    cli.add_argument('out', type=Path)
    args = cli.parse_args()
    try:
        reports = write_parity(args.baseline, args.candidate, args.out)
    except (ValueError, OSError, csv.Error, OverflowError) as exc:
        cli.error(str(exc))
    for metric, label in [('total', 'cases'), ('operation', 'imports')]:
        rows = [r for r in reports['parity.csv'] if r['metric'] == metric]
        flags = ('behind', 'behind_both', 'regressed')
        print(len(rows), label, *(f'{flag}={sum(r[flag] for r in rows)}' for flag in flags))
    for name, rows in reports.items():
        print(args.out / name, f'({len(rows)} rows)')


if __name__ == '__main__':
    main()
