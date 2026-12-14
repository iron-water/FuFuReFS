"""Generate the fixed native.py tree or execute the local T5 Python payload."""
import hashlib
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys

root = Path.cwd()
if any(root.iterdir()):
    raise RuntimeError('Expected empty workspace')
if sys.argv[1] == 'tiny10k':
    for i in range(10000):
        path = root / f'tree/d{i // 100:04d}/f{i:06d}.dat'
        if i % 100 == 0:
            path.parent.mkdir(parents=True)
        path.write_bytes(hashlib.shake_256(f'fufu-layer-pair-v1:{i}'.encode()).digest(1024))
    for path in [root, *root.rglob('*')]:
        os.utime(path, (1700000000, 1700000000))
else:
    plan = json.loads(Path(sys.argv[1]).read_text(encoding='utf-8'))
    job, = [r for r in plan if r['case'] == 'T5' and r['size'] == '10k']
    if hashlib.sha256(job['command'].encode()).hexdigest() != 'c3630c1ea07cb48919594ce1b124d897d9568360a34d9b024f92b7b00a82da99':
        raise ValueError('T5 command changed')
    executable, flag, program = shlex.split(job['command'])
    if (executable, flag, job['input']) != ('python3', '-c', 'empty-dir'):
        raise ValueError('Unexpected T5 command')
    subprocess.run([sys.executable, '-B', '-c', program], check=True)
