#!/usr/bin/env python3
"""Check `derived.write_derived` against the checked-in 2026-12-14 LayerPair tables.

    python -B -m unittest discover -s benchmarks/LayerPair -p 'test_*.py'

The three source tables are copied into a temporary directory first, so the run
never touches `results/`.
"""

from __future__ import annotations

import csv
import math
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

_HERE = Path(__file__).resolve().parent
if str(_HERE) not in sys.path:  # the module sits beside this test, not on a package path
    sys.path.insert(0, str(_HERE))

from derived import write_derived
from summarize import diagnostics, profiles


class ProfileTest(unittest.TestCase):
    def test_profile_costs_and_mixed_receipts(self):
        old = dict(case='T4', size='10k', prep_ms=200, unmount_ms=40)
        self.assertEqual(profiles([{}], [old])[0]['release_ms'], 40)
        warm = dict(old, warm=True, workers=128, prime_ms=150, adopted=1, release_ms=6)
        row = profiles([dict(workers=128)], [warm])[0]
        self.assertEqual((row['prime_ms'], row['release_ms'], row['close_ms']), (150, 6, 40))
        for bad in [dict(warm, workers=64), dict(warm, warm=False), dict(warm, case='FR1'),
                    dict(warm, prime_ms=201), dict(warm, release_ms=41), dict(warm, adopted=2)]:
            with self.assertRaises(ValueError):
                profiles([dict(workers=128)], [warm, bad])
        with self.assertRaises(ValueError):
            profiles([dict(workers=32)], [warm])
        with self.assertRaises(ValueError):
            profiles([], [warm, dict(old, workers=128)])
        self.assertEqual(profiles([], [dict(warm, adopted=0)])[0]['adopted'], 0)

_RESULTS = _HERE / 'results' / '2026-12-14'
_TABLES = ('paired.csv', 'cycles.csv', 'init.csv')


def read_table(path):
    with Path(path).open(encoding='utf-8-sig', newline='') as handle:
        return list(csv.DictReader(handle))


def write_table(path, rows):
    with Path(path).open('w', encoding='utf-8', newline='') as handle:
        table = csv.DictWriter(handle, list(rows[0]), lineterminator='\n')
        table.writeheader()
        table.writerows(rows)


class DerivedTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls._temporary = tempfile.TemporaryDirectory()
        cls.root = Path(cls._temporary.name)
        cls.source = cls.root / 'source'
        cls.source.mkdir()
        for name in _TABLES:
            shutil.copy2(_RESULTS / name, cls.source / name)
        cls.out = cls.root / 'out'
        write_derived(cls.source, cls.out)
        cls.lifecycle = read_table(cls.out / 'lifecycle.csv')
        cls.summary = {row['metric']: row for row in read_table(cls.out / 'summary.csv')}

    @classmethod
    def tearDownClass(cls):
        cls._temporary.cleanup()

    def variant(self, *edits):
        """Copy the tables and apply `(table, row, column, value)` edits.

        `row` None drops the column everywhere; `value` None blanks the cell.
        """
        directory = Path(tempfile.mkdtemp(dir=self.root))
        for name in _TABLES:
            shutil.copy2(self.source / name, directory / name)
        for name, row, column, value in edits:
            rows = read_table(directory / name)
            if row is None:
                for item in rows:
                    del item[column]
            else:
                rows[row][column] = '' if value is None else value
            write_table(directory / name, rows)
        return directory

    def test_headers_and_rows(self):
        self.assertEqual(list(self.lifecycle[0]),
                         ['case', 'size', 'layer_lifecycle_ms', 'fufu_lifecycle_ms', 'fufu_over_layer_lifecycle',
                          'layer_prep_total_ms', 'fufu_prep_total_ms', 'fufu_over_layer_prep_total',
                          'fufu_over_layer'])
        self.assertEqual(list(self.summary['total_geomean']),
                         ['metric', 'scope', 'n', 'layer_ms', 'fufu_ms', 'ratio'])
        paired = read_table(self.source / 'paired.csv')
        self.assertEqual(len(self.lifecycle), 27)
        self.assertEqual([(row['case'], row['size']) for row in self.lifecycle],
                         [(row['case'], row['size']) for row in paired])

    def test_lifecycle_recomputes_each_row(self):
        paired = read_table(self.source / 'paired.csv')
        for source, row in zip(paired, self.lifecycle, strict=True):
            with self.subTest(case=source['case'], size=source['size']):
                layer, fufu = float(source['layer_total_ms']), float(source['fufu_total_ms'])
                prep = {side: float(source[f'{side}_prep_ms']) for side in ('layer', 'fufu')}
                self.assertAlmostEqual(float(row['layer_prep_total_ms']), prep['layer'] + layer, places=9)
                self.assertAlmostEqual(float(row['fufu_prep_total_ms']), prep['fufu'] + fufu, places=9)
                self.assertAlmostEqual(float(row['fufu_over_layer_prep_total']),
                                       (prep['fufu'] + fufu) / (prep['layer'] + layer), places=9)
                self.assertAlmostEqual(float(row['fufu_over_layer']), fufu / layer, places=9)
                if source['layer_open_ms']:
                    for side in ('layer', 'fufu'):
                        self.assertAlmostEqual(
                            float(row[f'{side}_lifecycle_ms']),
                            math.fsum(float(source[f'{side}_{name}_ms'])
                                      for name in ('open', 'commit', 'close')), places=9)
                    self.assertAlmostEqual(float(row['fufu_over_layer_lifecycle']),
                                           float(row['fufu_lifecycle_ms']) / float(row['layer_lifecycle_ms']),
                                           places=9)

    def test_direct_read_keeps_four_phase_blank(self):
        row = next(item for item in self.lifecycle if item['case'] == 'FR1')
        self.assertEqual((row['layer_lifecycle_ms'], row['fufu_lifecycle_ms'],
                          row['fufu_over_layer_lifecycle']), ('', '', ''))
        self.assertEqual((row['layer_prep_total_ms'], row['fufu_prep_total_ms']),
                         ('1548.968306', '6996.0277'))
        self.assertEqual(row['fufu_over_layer_prep_total'], '4.51657252953502')
        self.assertEqual(row['fufu_over_layer'], '15.2642171050094')
        self.assertEqual((self.summary['FR1']['layer_ms'], self.summary['FR1']['fufu_ms']),
                         ('6.793542', '103.6981'))

    def test_w2_without_exec(self):
        row = next(item for item in self.lifecycle if item['case'] == 'W2')
        self.assertEqual((row['layer_lifecycle_ms'], row['fufu_lifecycle_ms']), ('440.669464', '6374.74'))
        self.assertEqual((self.summary['W2_lifecycle']['layer_ms'], self.summary['W2_lifecycle']['fufu_ms']),
                         ('440.669464', '6374.74'))
        w2 = next(item for item in read_table(self.source / 'paired.csv') if item['case'] == 'W2')
        for side, expected in (('layer', 440.669464), ('fufu', 6374.74)):
            self.assertAlmostEqual(expected, float(w2[f'{side}_total_ms']) - float(w2[f'{side}_exec_ms']),
                                   places=6)
        first = self.summary['W2_first_commit']
        self.assertEqual((first['layer_ms'], first['fufu_ms']), ('18.724405', '2931.8356'))
        commits = self.summary['W2_commit_median']
        self.assertEqual((commits['layer_ms'], commits['fufu_ms']), ('16.760516', '10.9703'))
        self.assertEqual((commits['n'], commits['scope']), ('19', 'cycles 2..20'))
        both = self.summary['W2_exec_commit_median']
        self.assertEqual((both['layer_ms'], both['fufu_ms']), ('31.90897', '89.3971'))

    def test_summary_means(self):
        self.assertEqual(self.summary['total_geomean']['ratio'], '2.18040940724944')
        self.assertEqual(self.summary['import_geomean']['ratio'], '4.97037169630727')
        self.assertEqual(self.summary['lifecycle_geomean']['ratio'], '2.22562964075388')
        self.assertEqual((self.summary['total_geomean']['n'], self.summary['import_geomean']['n']),
                         ('26', '3'))
        self.assertEqual(self.summary['total_geomean']['n'],
                         str(len(self.lifecycle) - 1))  # the direct read is not a workspace
        paired = [row for row in read_table(self.source / 'paired.csv') if row['layer_open_ms']]
        ratios = [float(row['fufu_total_ms']) / float(row['layer_total_ms']) for row in paired]
        self.assertAlmostEqual(float(self.summary['total_geomean']['ratio']),
                               math.exp(math.fsum(map(math.log, ratios)) / len(ratios)), places=12)
        imports = read_table(self.source / 'init.csv')
        operations = [float(row['fufu_operation_ms']) / float(row['layer_operation_ms']) for row in imports]
        self.assertAlmostEqual(float(self.summary['import_geomean']['ratio']),
                               math.exp(math.fsum(map(math.log, operations)) / len(operations)), places=12)

    def test_source_is_read_only_and_output_is_two_tables(self):
        directory = self.variant()
        before = {name: (directory / name).read_bytes() for name in _TABLES}
        write_derived(directory, directory / 'out')
        self.assertEqual(sorted(path.name for path in (directory / 'out').iterdir()),
                         ['lifecycle.csv', 'summary.csv'])
        for name in _TABLES:
            self.assertEqual((directory / name).read_bytes(), before[name])

    def test_rejects_broken_input(self):
        cases = {
            'missing column': ((('paired.csv', None, 'fufu_commit_ms', None),), 'paired.csv'),
            'missing import column': ((('init.csv', None, 'layer_operation_ms', None),), 'init.csv'),
            'empty cell': ((('paired.csv', 0, 'layer_total_ms', None),), 'empty layer_total_ms'),
            'text cell': ((('paired.csv', 0, 'fufu_total_ms', 'n/a'),), 'fufu_total_ms'),
            'not finite': ((('paired.csv', 0, 'fufu_total_ms', 'nan'),), 'fufu_total_ms'),
            'negative': ((('paired.csv', 0, 'fufu_close_ms', '-1'),), 'fufu_close_ms'),
            'half split': ((('paired.csv', 0, 'fufu_commit_ms', None),), 'incomplete four-phase split'),
            'total is not the phase sum': ((('paired.csv', 0, 'fufu_total_ms', '1'),), 'four-phase sum'),
            'cycles do not add up': ((('cycles.csv', 1, 'fufu_commit_ms', '0'),), 'cycles.csv'),
            'broken cycle number': ((('cycles.csv', 1, 'cycle', '7'),), 'cycles.csv'),
            'invented FR1 open': ((('paired.csv', -1, 'layer_open_ms', '0'),), 'FR1'),
            'missing import group': ((('init.csv', 0, 'group', 'block1k'),), 'init.csv'),
        }
        for label, (edits, expected) in cases.items():
            with self.subTest(label):
                directory = self.variant(*edits)
                with self.assertRaises(ValueError) as caught:
                    write_derived(directory, directory / 'out')
                self.assertIn(expected, str(caught.exception))
                self.assertFalse((directory / 'out').exists())

    def test_commit_compatibility(self):
        cycle = dict(cycle=1, exec_ms=10, commit_ms=7, incremental=False, hashedFiles=1, reusedHashes=0,
                     scannedDirectories=1, changedPaths=1, fallbackReason='Initial scan')
        receipt = dict(case='T4', size='1k', verified=True, ok=True, cycles=[cycle], exec_ms=10, commit_ms=7)
        out = self.root / 'local'
        diagnostics(out, [receipt])
        old, = read_table(out / 'commits.csv')
        self.assertEqual((old['checkpoint_ms'], old['publish_ms'], old['journal_records']), ('', '', ''))
        self.assertEqual(read_table(out / 'phases.csv'), [])
        cycle.update(checkpoint_ms=6, publish_ms=1, journalRecords=0)
        diagnostics(out, [receipt])
        new, = read_table(out / 'commits.csv')
        self.assertEqual((new['checkpoint_ms'], new['publish_ms'], new['journal_records']), ('6', '1', '0'))
        cycle['publish_ms'] = 2
        with self.assertRaisesRegex(ValueError, 'split'):
            diagnostics(out, [receipt])

    def test_read_ahead_budget(self):
        phase = dict(operation='open', cycle=None, phase='Apply', calls=1, wall_ms=1, parallel_worker_ms=1,
                     hash_ms=0, copy_ms=1, hashed_bytes=0, cloned_bytes=8388608, copied_bytes=7,
                     read_ahead_bytes=8388615, reference_limit_fallbacks=0, journal_records=0,
                     fallback_count=0, fallback_reason=None)
        cycle = dict(cycle=1, exec_ms=1, commit_ms=1, incremental=True, hashedFiles=1, reusedHashes=0,
                     scannedDirectories=0, changedPaths=1, fallbackReason=None)
        row = dict(case='E1', size='100 MiB', verified=True, ok=True, cycles=[cycle], exec_ms=1,
                   commit_ms=1, phases=[phase], read_ahead_budget=8388615)
        out = self.root / 'read-ahead'
        diagnostics(out, [row])
        self.assertEqual(read_table(out / 'phases.csv')[0]['read_ahead_bytes'], '8388615')
        with self.assertRaisesRegex(ValueError, 'exceeded'):
            diagnostics(out, [dict(row, read_ahead_budget=8388614)])
        with self.assertRaisesRegex(ValueError, 'mixed'):
            diagnostics(out, [row, dict(row, case='E2', read_ahead_budget=0)])
        with self.assertRaisesRegex(ValueError, 'invalid read-ahead phase'):
            diagnostics(out, [dict(row, phases=[dict(phase, phase='Save')])])

    def test_fr1_probe(self):
        digest = 'a' * 64
        hit = dict(call_ms=1, file_sha256=digest, loads=0, validations=1)
        cold = dict(hit, loads=1, validations=0, call_ms=50)
        phase = dict(operation='read', cycle=None, phase='ValidateReadIndex', calls=1, wall_ms=1,
                     parallel_worker_ms=0, hash_ms=0, copy_ms=0, hashed_bytes=0, cloned_bytes=0, copied_bytes=0,
                     reference_limit_fallbacks=0, journal_records=0, fallback_count=0, fallback_reason=None)
        row = dict(case='FR1', size='10k', verified=True, ok=True, cycles=[], file_sha256=digest, call_ms=3,
                   phases=[phase], fr1=dict(cache_entries=65536, repeated=[hit] * 5, reopened=[cold, hit]))
        out = self.root / 'fr1'
        diagnostics(out, [row])
        reads = read_table(out / 'fr1.csv')
        self.assertEqual([r['call_ms'] for r in reads], ['3', '1', '1', '1', '1', '1', '50', '1'])
        self.assertEqual([r['process'] for r in reads], ['original'] * 6 + ['reopened'] * 2)
        row['fr1']['reopened'][0] = hit
        with self.assertRaisesRegex(ValueError, 'index counts'):
            diagnostics(out, [row])
        row['fr1']['reopened'][0] = dict(cold, file_sha256='b' * 64)
        with self.assertRaisesRegex(ValueError, 'content'):
            diagnostics(out, [row])

    def test_rejects_missing_table(self):
        directory = self.variant()
        (directory / 'init.csv').unlink()
        with self.assertRaises(ValueError) as caught:
            write_derived(directory, directory / 'out')
        self.assertIn('init.csv', str(caught.exception))


if __name__ == '__main__':
    unittest.main()
