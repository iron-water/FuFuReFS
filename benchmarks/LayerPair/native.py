"""Reproduce the three fresh-database inputs to LayerFS's benchmark_init example on Linux."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import stat
import subprocess
import tarfile
import tempfile

GROUPS = [('tiny1k', 1000, 1024), ('block1k', 1000, 8192), ('tiny10k', 10000, 1024)]
# Extra imports are independent of the fixed 27 cases and three reference imports.
EXTENDED = [('empty-files', 1000, 0), ('bytes64', 1000, 64), ('tail4095', 1000, 4095),
            ('block4096', 1000, 4096), ('tail4097', 1000, 4097), ('block64k', 500, 65536),
            ('mib1', 32, 1 << 20), ('mib32', 2, 32 << 20), ('mib100', 1, 100 << 20),
            ('flat', 10000, 1024), ('deep', 1000, 1024), ('duplicate1', 10000, 1024),
            ('duplicate1000', 10000, 1024), ('wide50k', 50000, 64)]


def verify(exe, tree, db, receipt, output):
    """Use LayerFS's namespace verifier on an independent copy. It opens a writer to provide WAL files."""
    manifest = bytearray()
    digest = hashlib.sha256()
    for path in [tree, *sorted(tree.rglob('*'))]:
        item = path.lstat()
        name = path.relative_to(tree).as_posix()
        if stat.S_ISDIR(item.st_mode):
            kind, size, sha = 'd', 0, '-'
        elif stat.S_ISREG(item.st_mode):
            kind, size, sha = 'f', item.st_size, hashlib.sha256(path.read_bytes()).hexdigest()
            digest.update(name.encode() + b'\n' + bytes.fromhex(sha))
        else:
            raise ValueError(f'Unexpected entry {path}')
        manifest.extend(f'{name}\t{kind}\t{stat.S_IMODE(item.st_mode)}\t{item.st_mtime_ns}\t{size}\t{sha}\n'.encode())
    with tempfile.TemporaryDirectory(dir=db.parent) as scratch:
        copy = Path(scratch) / 'verify.db'
        shutil.copyfile(db, copy)
        listing = Path(scratch) / 'manifest.tsv'
        listing.write_bytes(manifest)
        # benchmark_init.rs supplies the same fixed test key and stores both catalogs in one SQLite file.
        env = dict(os.environ, LAYERFS_HISTORY_CURSOR_KEY='28' * 32)
        test = subprocess.run([exe, copy, copy, receipt['root'], receipt['stack'], listing,
                               hashlib.sha256(manifest).hexdigest(), 'durable'], env=env,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if test.returncode:
            raise RuntimeError(test.stderr.decode(errors='replace'))
        report = json.loads(test.stdout)
    if report['status'] != 'PASS' or report['paths'] != receipt['entries'] or report['root'] != receipt['root']:
        raise ValueError(f'Unexpected namespace receipt for {tree}')
    report['input_sha256'] = digest.hexdigest()
    output.write_text(json.dumps(report, indent=2) + '\n')
    return report


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('exe', type=Path)
    cli.add_argument('local', type=Path, help='New ext4 scratch directory')
    cli.add_argument('native', type=Path, help='New output directory visible from Windows')
    cli.add_argument('--extended', action='store_true')
    args = cli.parse_args()
    groups = EXTENDED if args.extended else GROUPS
    exe = args.exe.resolve(strict=True)
    local = args.local.resolve()
    local.mkdir(mode=0o700)
    args.native.mkdir(parents=True)
    for name, count, size in groups:
        tree = local / name
        for i in range(count):
            folder = 'tree' if name == 'flat' else 'tree/' + 'd/' * 50 if name == 'deep' else f'tree/d{i // 100:04d}'
            path = tree / folder / f'f{i:06d}.dat'
            path.parent.mkdir(parents=True, exist_ok=True)
            key = i % int(name[9:]) if name.startswith('duplicate') else i
            path.write_bytes(hashlib.shake_256(f'fufu-layer-pair-v1:{key}'.encode()).digest(size))
        for path in [tree, *tree.rglob('*')]:
            os.utime(path, (1700000000, 1700000000))
    fmt = tarfile.PAX_FORMAT if args.extended else tarfile.USTAR_FORMAT
    with tarfile.open(args.native / 'inputs.tar', 'w', format=fmt) as tar:
        for name, _, _ in groups:
            tar.add(local / name, arcname=name)
    for name, count, _ in groups:
        db = local / (name + '.db')
        tree = local / name
        with (args.native / f'run_{name}.stderr.txt').open('wb') as log:
            run = subprocess.run([exe, tree, db, 'main', 'durable', '30'], stdout=subprocess.PIPE, stderr=log, check=True)
        (args.native / f'run_{name}.stdout.json').write_bytes(run.stdout)
        data = json.loads(run.stdout)
        conn = sqlite3.connect(db.as_uri() + '?mode=ro&immutable=1', uri=True)
        try:
            integrity = conn.execute('PRAGMA quick_check').fetchall()
        finally:
            conn.close()
        directories = 2 if name == 'flat' else 52 if name == 'deep' else (count + 99) // 100 + 2
        if integrity != [('ok',)] or data['entries'] != count + directories or data['status'] != 'COMPLETE':
            raise ValueError(name)
        report = verify(exe.with_name('verify_namespace'), tree, db, data, args.native / f'verify_{name}.json')
        print(name, data['operation_ns'] / 1e6, 'ms', report['input_sha256'])


if __name__ == '__main__':
    main()
