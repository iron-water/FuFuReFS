"""Independent extra paired plan. Derive expected trees on an ordinary directory, never on a tested Store."""
import argparse
import csv
import hashlib
import json
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile

from fixtures import tree_digest


def tasks():
    for count in (1000, 10000):
        tree = f'tiny-tree-{count}'
        prelude = f'''from pathlib import Path
import os, random, hashlib
n={count}
paths=[Path(f"d{{i//100}}/f{{i%100}}") for i in random.Random(7301).sample(range(n), n)]
'''
        for kind, code in [
            ('sample', 'h=hashlib.sha256()\nfor p in paths[:32]: h.update(p.read_bytes())\nPath("sample.sha").write_bytes(h.digest())'),
            ('stat', 'total=sum(p.stat().st_size for p in paths)\nPath("size").write_bytes(str(total).encode())'),
            ('hash', 'h=hashlib.sha256()\nfor p in paths: h.update(p.read_bytes())\nPath("all.sha").write_bytes(h.digest())'),
            ('replace', 'for p in paths[:100]:\n t=p.with_suffix(".temp")\n t.write_bytes(b"new-contents")\n os.replace(t,p)'),
            ('rename', 'for p in paths[:100]: p.rename(p.with_suffix(".moved"))'),
            ('mkdir', 'for i in range(50):\n d=Path(f"src/d{i}")\n d.mkdir(parents=True)\n (d/"item").write_bytes(b"item")'),
            ('delete', 'for p in paths[:n//10]: p.unlink()')]:
            yield kind, tree, str(count), prelude + code
        for fraction in (1, count // 100, count // 2):
            yield f'edit{fraction}', tree, str(count), prelude + f'''for p in paths[:{fraction}]:
 data=p.read_bytes()
 p.write_bytes(bytes(v^1 for v in data) or b"x")'''
    for amount in (1, 100):
        tree = f'large-file-{amount << 20}'
        for kind, code in [('randomread', '''h=hashlib.sha256()
with p.open("rb") as f:
 for pos in pages:
  f.seek(pos*4096)
  part=f.read(4096)
  assert len(part)==4096
  h.update(part)
Path("pages.sha").write_bytes(h.digest())'''), ('randomwrite', '''with p.open("r+b") as f:
 for pos in pages:
  f.seek(pos*4096)
  f.write(b"z"*4096)'''), ('extend', '''with p.open("r+b") as f:
 f.seek(p.stat().st_size+(4<<20))
 f.write(b"tail")''')]:
            yield kind, tree, f'{amount}MiB', '''from pathlib import Path
import hashlib, random
p=Path("big")
pages=random.Random(7301).sample(range(p.stat().st_size//4096),128)
''' + code


def create(fixtures, destination):
    rows, before = [], {}
    for kind, name, size, script in tasks():
        tree = fixtures / name
        if name not in before:
            before[name] = tree_digest(tree)
        with tempfile.TemporaryDirectory(dir=fixtures.parent) as temp:
            work = Path(temp) / 'work'
            shutil.copytree(tree, work)
            subprocess.run([sys.executable, '-I', '-S', '-c', script], cwd=work, check=True, timeout=60)
            after = tree_digest(work)
            if after == before[name]:
                raise ValueError('No observable output: ' + kind)
        rows.append(dict(suite='extra', case=kind, size=size, input=name, command='python3 -I -S -c ' + shlex.quote(script),
                         budget=60, prepBudget=90, before=before[name], after=after))
    blob = json.dumps(rows, sort_keys=True, separators=(',', ':')).encode()
    with destination.open('xb') as f:
        f.write(blob)
    print(len(rows), hashlib.sha256(blob).hexdigest())


def compare(base, dest):
    plan = json.loads((base / 'plan.json').read_bytes())
    def read(name):
        return [json.loads(line) for line in (base / name).read_text(encoding='utf-8-sig').splitlines()]
    calls = read('calls.jsonl')
    if (base / 'cleanup.txt').read_text().strip() != 'COMPLETE':
        raise ValueError('Incomplete cleanup')
    def successful(verb):
        return [c for c in calls if c['ok'] and ' '.join(c['argv'][1:3]) == verb]
    for verb in ('workspace mount', 'workspace exec', 'workspace commit', 'workspace unmount', 'project export', 'store create', 'store remove'):
        if len(successful(verb)) != len(plan):
            raise ValueError(verb)
    if ({c['argv'][3] for c in successful('store create')} != {c['argv'][3] for c in successful('store remove')} or
            any(c['data']['exit_code'] != 0 for c in successful('workspace exec'))):
        raise ValueError('Unbalanced stores or command failure')
    pairs = []
    for case, layer, ff in zip(plan, read('layer.jsonl'), read('fufu.jsonl'), strict=True):
        row = {k: case[k] for k in ('case', 'size', 'before', 'after')}
        for title, receipt in [('layer', layer), ('fufu', ff)]:
            if not receipt['ok'] or not receipt['verified'] or any(receipt[k] != case[k] for k in row if k in case):
                raise ValueError(f'{title} {case["case"]}')
            for key in ('prep', 'mount', 'exec', 'commit', 'unmount'):
                row[title + '_' + key] = receipt[key + '_ms']
            row[title + '_total'] = sum(receipt[k + '_ms'] for k in ('mount', 'exec', 'commit', 'unmount'))
        step, = ff['cycles']
        row.update(ratio=row['fufu_total']/row['layer_total'], incremental=step['incremental'],
                   hashed=step['hashedFiles'], changed=step['changedPaths'])
        pairs.append(row)
    if len(pairs) != 26:
        raise ValueError('Incomplete plan')
    with dest.open('x', newline='', encoding='utf-8') as file:
        writer = csv.DictWriter(file, pairs[0].keys(), lineterminator='\n')
        writer.writeheader()
        writer.writerows(pairs)
    print(len(pairs), 'verified', sum(r['ratio'] < 1 for r in pairs), 'faster on Windows')


if __name__ == '__main__':
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument('action', choices=['create', 'compare'])
    cli.add_argument('input', type=Path)
    cli.add_argument('out', type=Path)
    args = cli.parse_args()
    (create if args.action == 'create' else compare)(args.input, args.out)
