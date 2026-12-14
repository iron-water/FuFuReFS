"""Derive LayerPair timings from a complete, previously verified CSV suite (no raw receipts needed)."""
import csv
import math
from pathlib import Path
from statistics import median

SIDES = ('layer', 'fufu')
PHASES = ('open', 'exec', 'commit', 'close')


def _read(source, name, columns):
    path = source / name
    if not path.is_file():
        raise ValueError(f'{name}: no such table in {source}')
    with path.open(encoding='utf-8-sig', newline='') as handle:
        reader = csv.DictReader(handle)
        missing = set(columns) - set(reader.fieldnames or [])
        if missing:
            raise ValueError(f'{name}: missing columns {sorted(missing)}')
        return list(reader)


def _ms(row, field, where):
    text = (row[field] or '').strip()
    if not text:
        raise ValueError(f'{where}: empty {field}')
    try:
        value = float(text)
    except ValueError:
        value = math.nan
    if not math.isfinite(value) or value < 0:
        raise ValueError(f'{where}: invalid {field} {text!r}')
    return value


def _ratio(layer, fufu, where):
    if layer <= 0 or fufu <= 0 or not math.isfinite(fufu / layer):
        raise ValueError(f'{where}: ratios require positive finite times')
    return fufu / layer


def _paired(rows):
    seen, table = set(), []
    direct = repeat = None
    for n, row in enumerate(rows, 2):
        case, size = row['case'], row['size']
        where = f'paired.csv line {n} ({case} {size})'
        if not case or not size or (case, size) in seen:
            raise ValueError(f'{where}: missing or duplicate case/size')
        seen.add((case, size))
        total = [_ms(row, f'{s}_total_ms', where) for s in SIDES]
        prep_total = [_ms(row, f'{s}_prep_ms', where) + t for s, t in zip(SIDES, total)]
        life = []
        for side, elapsed in zip(SIDES, total):
            fields = [f'{side}_{p}_ms' for p in PHASES]
            if case == 'FR1':
                if any(row[f] for f in fields):
                    raise ValueError(f'{where}: FR1 must have empty phase fields')
                continue
            if not all(row[f] for f in fields):
                raise ValueError(f'{where}: incomplete four-phase split')
            opened, executed, committed, closed = (_ms(row, f, where) for f in fields)
            if not math.isclose(opened + executed + committed + closed, elapsed, abs_tol=1e-6):
                raise ValueError(f'{where}: {side} total differs from four-phase sum')
            life.append(math.fsum((opened, committed, closed)))
        if case == 'FR1':
            if direct is not None:
                raise ValueError('paired.csv: duplicate FR1')
            direct = total
        if case == 'W2':
            if repeat is not None:
                raise ValueError('paired.csv: duplicate W2')
            repeat = row, life
        table.append(dict(case=case, size=size, layer_lifecycle_ms=life[0] if life else None,
                          fufu_lifecycle_ms=life[1] if life else None,
                          fufu_over_layer_lifecycle=_ratio(*life, where) if life else None,
                          layer_prep_total_ms=prep_total[0], fufu_prep_total_ms=prep_total[1],
                          fufu_over_layer_prep_total=_ratio(*prep_total, where), fufu_over_layer=_ratio(*total, where)))
    if len(table) != 27 or direct is None or repeat is None:
        raise ValueError('paired.csv: expected 26 complete workspaces including W2, plus FR1')
    return table, direct, repeat


def _write(path, rows):
    with path.open('w', encoding='utf-8', newline='') as output:
        writer = csv.DictWriter(output, rows[0].keys(), lineterminator='\n')
        writer.writeheader()
        for row in rows:
            writer.writerow({k: format(v, '.15g') if isinstance(v, float) else v for k, v in row.items()})


def write_derived(source: Path, out: Path) -> tuple[Path, Path]:
    """Use original millisecond values, never the rounded paired.csv ratio. Validate before writing."""
    paired_fields = [f'{s}_{p}_ms' for s in SIDES for p in ('prep', 'total', *PHASES)]
    table, direct, (w2, life) = _paired(_read(source, 'paired.csv', ['case', 'size', *paired_fields]))
    groups = _read(source, 'init.csv', ['group', 'layer_operation_ms', 'fufu_operation_ms'])
    if len(groups) != 3 or {r['group'] for r in groups} != {'tiny1k', 'tiny10k', 'block1k'}:
        raise ValueError('init.csv: expected all three distinct import groups')
    imports = [_ratio(*(_ms(r, f'{s}_operation_ms', 'init.csv') for s in SIDES), 'init.csv') for r in groups]
    fields = [f'{s}_{p}_ms' for s in SIDES for p in ('exec', 'commit')]
    cycles = _read(source, 'cycles.csv', ['cycle', *fields])
    if [r['cycle'] for r in cycles] != [str(n) for n in range(1, 21)]:
        raise ValueError('cycles.csv: expected W2 cycles 1..20 in order')
    for field in fields:
        for row in cycles:
            row[field] = _ms(row, field, 'cycles.csv')
        if not math.isclose(math.fsum(r[field] for r in cycles), float(w2[field]), abs_tol=1e-6):
            raise ValueError(f'cycles.csv: {field} adds up to a different W2 total')

    summary = []

    def geomean(metric, scope, ratios):
        ratio = math.exp(math.fsum(map(math.log, ratios)) / len(ratios))
        summary.append(dict(metric=metric, scope=scope, n=len(ratios), layer_ms=None, fufu_ms=None, ratio=ratio))

    def comparison(metric, scope, n, values):
        a, b = values
        summary.append(dict(metric=metric, scope=scope, n=n, layer_ms=a, fufu_ms=b, ratio=_ratio(a, b, metric)))

    workspaces = [r for r in table if r['case'] != 'FR1']
    geomean('total_geomean', 'paired complete workspaces', [r['fufu_over_layer'] for r in workspaces])
    geomean('lifecycle_geomean', 'paired complete workspaces', [r['fufu_over_layer_lifecycle'] for r in workspaces])
    geomean('import_geomean', 'init operation', imports)
    comparison('FR1', 'direct read', 1, direct)
    comparison('W2_first_commit', 'cycle 1', 1, [cycles[0][f'{s}_commit_ms'] for s in SIDES])
    comparison('W2_commit_median', 'cycles 2..20', 19,
               [median(c[f'{s}_commit_ms'] for c in cycles[1:]) for s in SIDES])
    comparison('W2_exec_commit_median', 'cycles 2..20', 19,
               [median(c[f'{s}_exec_ms'] + c[f'{s}_commit_ms'] for c in cycles[1:]) for s in SIDES])
    comparison('W2_lifecycle', 'total minus exec', 1, life)
    out.mkdir(parents=True, exist_ok=True)
    paths = out / 'lifecycle.csv', out / 'summary.csv'
    _write(paths[0], table)
    _write(paths[1], summary)
    return paths
