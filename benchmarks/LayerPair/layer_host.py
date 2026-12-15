"""Run the pinned upstream cases on an isolated LayerFS Linux host, without Docker."""
import argparse
import dataclasses
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
import time

from fixtures import tree_digest

RUNNER = 'f432d897f0764260a70b639745c1e0ac3e8c8c6878a0fcae76500fed0fcc4c1c'
PLAN = '78993b6fbd60b3d7e81a2f9e0767edfdbda573c4498335cf80acee34067e2f69'


def cleanup_owned(tracker, cli, pause=time.sleep):
    """Retry only a still-owned store during the host daemon idle window. Calls remain in the raw log."""
    records = tracker.cleanup(cli)
    for delay in (2, 5, 10):
        failed = [r for r in records if not r.ok]
        if not failed or any(r.kind != 'store' or 'InUse' not in (r.detail or '') for r in failed):
            break
        if set(tracker.stores) != {r.name for r in failed} or tracker.workspaces or tracker.sandboxes or tracker.databases:
            break
        pause(delay)
        records = [r for r in records if r.ok] + tracker.cleanup(cli)
    return records


def host_runner(suite, root):
    """Adapt a private copy. Preserve the upstream timers, commands and error paths."""
    src = suite / 'shared/src/runner.py'
    if hashlib.sha256(src.read_bytes()).hexdigest() != RUNNER:
        raise ValueError('Unexpected upstream runner')
    package = root / 'shared'
    shutil.copytree(suite / 'shared', package, ignore=shutil.ignore_patterns('__pycache__'))
    code = src.read_text()
    # Only one-shot and repeat-cycles use host mounts. Store calls need no changes.
    start = code.index('def run_workspace_one_shot(')
    end = code.index('def run_concurrent_commits(')
    segment = code[start:end]
    for _ in range(2):
        a = segment.index('        sb_res = cli.call(')
        b = segment.index('        tracker.add_sandbox(sandbox)', a)
        segment = segment[:a] + segment[b + len('        tracker.add_sandbox(sandbox)'):]
    if segment.count('"--sandbox", sandbox') != 3:
        raise ValueError('Unexpected mount commands')
    segment = segment.replace('"--sandbox", sandbox', '"--host"')
    # Keep the stores around for out-of-band verification and the host daemon idle timeout.
    segment = segment.replace('        recs = tracker.cleanup(cli)\n        cleanup_agg.record_tracker(row_label, tracker, recs)',
                              '        cli.pending.append((row_label, tracker))')
    segment = segment.replace('        recs = tracker.cleanup(cli)\n        cleanup_agg.record_tracker(case, tracker, recs)',
                              '        cli.pending.append((case, tracker))')
    if segment.count('cli.pending.append') != 2:
        raise ValueError('Unexpected cleanup hooks')
    (package / 'src/runner.py').write_text(code[:start] + segment + code[end:])
    sys.path.insert(0, str(root))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ('suite', 'cli', 'fixtures', 'plan', 'out'):
        parser.add_argument('--' + key, type=Path, required=True)
    parser.add_argument('--extended', action='store_true')
    args = parser.parse_args()
    expected = '1eabddb882e2cddf8945455ec49c121b16df7218cdbe6bbb4ad202759b15c27f' if args.extended else PLAN
    data = args.plan.read_bytes()
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError('Check the workload plan before running its commands')
    rows = json.loads(data)
    if len(rows) != (26 if args.extended else 27):
        raise ValueError('Unexpected plan size')
    root = args.out.resolve()
    root.mkdir(mode=0o700)
    host_runner(args.suite, root)
    from shared.src.cli import LayerFSCLI
    from shared.src.generators import prepare_store_on_host
    from shared.src.resources import CampaignCleanup
    from shared.src.runner import run_workspace_one_shot, run_repeat_cycles, run_store_call

    class RecordedCLI(LayerFSCLI):
        def __init__(self):
            exe = args.cli.resolve(strict=True)
            super().__init__(exe, root / 'home', extra_env={'PATH': str(exe.parent) + os.pathsep + os.environ['PATH']})
            self.pending = []
            self.read_text = None
            self.key = 'home'

        def call(self, argv, **kwargs):
            result = super().call([*argv, '--json'], **kwargs)
            if argv[:2] == ['file', 'read'] and result.ok:
                self.read_text = result.data['text'].encode()
            with (root / 'calls.jsonl').open('a') as out:
                print(json.dumps(dict(key=self.key, **dataclasses.asdict(result))), file=out)
            return result

        def checked(self, *argv):
            res = self.call(list(argv), timeout_s=90)
            if not res.ok:
                raise RuntimeError(res.error)
            return res.data

    os.environ.pop('LAYERFS_BUILD', None)
    os.environ['LAYERFS_CALLER'] = 'bench'
    cli = RecordedCLI()
    clean = CampaignCleanup()
    cli.checked('home', 'init')
    success = 0
    try:
        for row in rows:
            case, size = row['case'], row['size']
            cli.key = case + '/' + size
            tree = args.fixtures.resolve() / row['input']
            if tree.parent != args.fixtures.resolve() or not tree.is_dir():
                raise ValueError('Invalid input path')
            initial = {}

            def prepare(client, tracker, store, project):
                prep = prepare_store_on_host(client, tracker, store, project, tree, branch='lane',
                                             move_to_machine=None, prep_budget_s=row['prepBudget'])
                initial.update(project=f'{store}/{project}', commit=prep.first_commit)
                if case == 'FR1':
                    return prep, ['file', 'read', initial['project'], 'lane', '/d000/f001.py'], None
                return prep

            common = dict(suite=row['suite'], case=case, budget_s=row['budget'], prepare_fn=prepare)
            # Host mounts have neither a machine placement step nor a sandbox image.
            if case == 'W2':
                result = run_repeat_cycles(cli, None, clean, **common, branch='lane', keep_open=True, cycles=20,
                                           command_for_cycle=lambda i: row['command'].format(i=i))
            elif case == 'FR1':
                result = run_store_call(cli, clean, **common, size=size, call_display='file read s/p lane /d000/f001.py')
            else:
                result = run_workspace_one_shot(cli, None, clean, **common, size=size, branch='lane', command=row['command'])
            measured = dataclasses.asdict(result)
            measured.update(before=row['before'], after=None, verified=False)
            try:
                if result.ok:
                    if case == 'FR1':
                        data = (tree / 'd000/f001.py').read_bytes()
                        if cli.read_text != data:
                            raise ValueError('Direct read differs from source')
                        measured['file_sha256'] = hashlib.sha256(data).hexdigest()
                    else:
                        project = initial['project']
                        head = cli.checked('branch', 'get', project, 'main')['commit']
                        if not initial['commit'] or head != initial['commit']:
                            raise ValueError('main moved')
                        output = root / 'export'
                        cli.checked('project', 'export', project, str(output), '--branch', 'lane')
                        measured['after'] = tree_digest(output)
                        shutil.rmtree(output)
                        if measured['after'] != row['after']:
                            raise ValueError('Export of committed lane differs from expected tree')
                    measured['verified'] = True
                    success += 1
            except Exception as ex:
                measured['reason'] = str(ex)
            with (root / 'layer.jsonl').open('a') as out:
                print(json.dumps(measured), file=out)
            print(cli.key, 'verified' if measured['verified'] else 'FAILED ' + measured['reason'], flush=True)
            if not result.ok and cli.pending and cli.pending[-1][1].workspaces:
                break  # Never start another mount on top of a failed row.
    finally:
        cli.key = 'cleanup'
        if cli.pending:
            time.sleep(17)  # Host daemons may still be serving their idle window.
        for label, tracker in cli.pending:
            recs = cleanup_owned(tracker, cli)
            clean.record_tracker(label, tracker, recs)
        (root / 'cleanup.txt').write_text(clean.render() + '\n')
        print(clean.render(), flush=True)
    if not clean.is_complete or success != len(rows):
        raise SystemExit(f'{success}/{len(rows)} rows verified')


if __name__ == '__main__':
    main()
