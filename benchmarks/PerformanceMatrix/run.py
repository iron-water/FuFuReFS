"""Serial, one-process-per-case matrix. Never drop a failed row or flush the host's caches."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import time


def cases():
    # name, count, bytes, layout, per-operation workers, simultaneous workspaces, edits, rounds,
    # read-index entries, copy mode, shared copy task budget
    for size, count in [(0, 512), (64, 512), (1024, 512), (4095, 512), (4096, 512), (4097, 512),
                        (8192, 512), (65536, 128), (1 << 20, 32), (32 << 20, 2), (100 << 20, 1)]:
        modes = ['Auto', 'PhysicalCopy']
        if size % 3 == 1:
            modes.reverse()
        for mode in modes:
            yield 'clone', ('clone', count, size, 'wide', 8, 1, max(1, count // 10), 3, 65536, mode, 0)
    for shape in ('flat', 'pair', 'skew', 'wide', 'deep', 'mixed'):
        for workers in (1, 8):
            yield 'trees', ('clone', 1500, 1024, shape, workers, 1, 15, 3, 65536, 'Auto', 0)
    for lanes in (1, 2, 4, 8):
        for workers, cap in [(1, 0), (2, 0), (4, 0), (8, 0), (8, 4), (8, 8)]:
            yield 'fleet', ('fleet', 1000, 1024, 'wide', workers, lanes, 10, 3, 65536, 'Auto', cap)
    for count in (0, 1, 1000, 10000):
        for cache in (0, 65536):
            yield 'index', ('index', count, 64, 'wide', 8, 1, 0, 6, cache, 'Auto', 0)
    for edits in (0, 1, 10, 100, 500, 1000):
        yield 'history', ('history', 1000, 1024, 'wide', 8, 1, edits, 6, 65536, 'Auto', 0)
    yield 'history', ('history', 1000, 1024, 'mixed', 8, 1, 1, 40, 65536, 'Auto', 0)
    for size in [1 << 20, 32 << 20, 100 << 20, 256 << 20]:
        for mode in ('Auto', 'PhysicalCopy'):
            yield 'large', ('large', 1, size, 'flat', 8, 1, 1, 5, 65536, mode, 0)
    for count in (2, 3, 4, 8):
        yield 'large', ('history', count, 8 << 20, 'flat', 8, 1, count, 5, 65536, 'Auto', 0)
    for count in (10000, 100000, 300000):
        yield 'scale', ('fleet', count, 1024, 'wide', 8, 1, 1, 2, 65536, 'Auto', 0)
        yield 'scale', ('index', count, 64, 'wide', 8, 1, 0, 4, 400000, 'Auto', 0)
    yield 'scale', ('index', 100000, 64, 'wide', 8, 1, 0, 4, 65536, 'Auto', 0)


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('dll', type=Path)
    cli.add_argument('parent', type=Path)
    cli.add_argument('out', type=Path)
    cli.add_argument('groups', nargs='+', choices=sorted({g for g, _ in cases()}))
    args = cli.parse_args()
    version = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in args.dll.parent.glob('*.dll')}
    with args.out.open('x', encoding='utf-8') as out:
        for i, (group, params) in enumerate(cases()):
            if group not in args.groups:
                continue
            start = time.perf_counter()
            run = subprocess.run(['dotnet', args.dll, args.parent, *map(str, params)], capture_output=True)
            row = dict(id=i, group=group, params=params, binaries=version, code=run.returncode,
                       process_ms=1000 * (time.perf_counter() - start))
            try:
                data = json.loads(run.stdout)
                if run.returncode or not data['verified'] or sum('lifecycle' not in r for r in data['rows']) != params[7]:
                    raise ValueError('Incomplete case')
                row['data'] = data
            except Exception:
                row['error'] = (run.stdout + run.stderr).decode(errors='replace')
                raise
            finally:
                print(json.dumps(row, separators=(',', ':')), file=out, flush=True)
            print(i, group, params[1:7], round(row['process_ms']), 'ms', flush=True)


if __name__ == '__main__':
    main()
