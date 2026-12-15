"""Run with python -B benchmarks/LayerPair/test_parity.py from the repository root."""
import csv
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

from parity import write_parity

RESULTS = HERE / 'results'
BASE = RESULTS / '2026-12-15'
NEXT = RESULTS / '2026-12-15-next'
DELIVERY = NEXT / 'delivery'
TABLES = ('paired.csv', 'init.csv', 'checks.csv', 'cycles.csv')


def read(path):
    with path.open(encoding='utf-8-sig', newline='') as stream:
        return list(csv.DictReader(stream))


def write(path, rows):
    with path.open('w', encoding='utf-8', newline='') as stream:
        writer = csv.DictWriter(stream, rows[0], lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)


class ParityTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root / 'out'

    def copy_candidate(self):
        dest = Path(tempfile.mkdtemp(dir=self.root))
        for name in TABLES:
            shutil.copyfile(DELIVERY / name, dest / name)
        return dest

    def test_historical_totals_and_independent_flags(self):
        write_parity(BASE, DELIVERY, self.out)
        rows = read(self.out / 'parity.csv')
        cases, imports = rows[:27], rows[27:]
        self.assertEqual(len(rows), 30)
        self.assertEqual([(r['case'], r['size']) for r in cases],
                         [(r['case'], r['size']) for r in read(BASE / 'paired.csv')])
        self.assertEqual([(r['case'], r['size']) for r in imports],
                         [('Init', group) for group in ('tiny1k', 'block1k', 'tiny10k')])
        flags = ('behind', 'behind_both', 'regressed')
        self.assertEqual([sum(r[k] == 'True' for r in cases) for k in flags], [20, 19, 8])
        self.assertEqual([sum(r[k] == 'True' for r in imports) for k in flags], [1, 1, 1])
        # T2 1k got faster even though its relative ratio deteriorated.
        t2 = next(r for r in cases if (r['case'], r['size']) == ('T2', '1k'))
        self.assertEqual([t2[k] for k in flags], ['True', 'True', 'False'])
        self.assertAlmostEqual(float(t2['fufu_over_layer']), 781.1887 / 487.292142, places=12)
        self.assertGreater(float(t2['fufu_over_layer']), float(t2['base_fufu_over_layer']))
        self.assertEqual(float(t2['fufu_delta_ms']), -2.6015)
        # block1k won despite taking longer than in the baseline.
        block = imports[1]
        self.assertEqual([block[k] for k in flags], ['False', 'False', 'True'])
        self.assertEqual(float(block['gap_ms']), -3413.667011)
        self.assertAlmostEqual(float(block['fufu_over_base']), 560.8354 / 536.2876)
        self.assertEqual((cases[-1]['case'], cases[-1]['fufu_ms']), ('FR1', '1.7237'))

    def test_four_phases_and_w2(self):
        write_parity(BASE, DELIVERY, self.out)
        phases = read(self.out / 'parity-phases.csv')
        self.assertEqual(len(phases), 104)
        self.assertFalse(any(r['case'] == 'FR1' for r in phases))
        for total in read(self.out / 'parity.csv')[:26]:
            parts = [r for r in phases if (r['case'], r['size']) == (total['case'], total['size'])]
            self.assertEqual([r['metric'] for r in parts], ['open', 'exec', 'commit', 'close'])
            for field in ('base_layer_ms', 'base_fufu_ms', 'layer_ms', 'fufu_ms', 'gap_ms', 'fufu_delta_ms'):
                self.assertAlmostEqual(sum(float(r[field]) for r in parts), float(total[field]), places=8)
        cycles = read(self.out / 'parity-w2.csv')
        self.assertEqual(len(cycles), 63)
        by_key = {(r['cycle'], r['metric']): r for r in cycles}
        first = by_key['1', 'commit']
        self.assertEqual((first['base_fufu_ms'], first['fufu_ms'], first['regressed']), ('24.9661', '297.4084', 'True'))
        for i, row in enumerate(read(DELIVERY / 'cycles.csv'), 1):
            for metric in ('exec', 'commit'):
                for engine in ('layer', 'fufu'):
                    self.assertEqual(by_key[str(i), metric][f'{engine}_ms'], row[f'{engine}_{metric}_ms'])
        for metric, expected in [('commit', (18.162194, 12.2094)), ('exec_commit', (34.036898, 113.5275))]:
            med = by_key['median 2..20', metric]
            self.assertEqual((float(med['layer_ms']), float(med['fufu_ms'])), expected)

    def test_identical_inputs_and_order_independent_join(self):
        candidate = self.copy_candidate()
        for name in ('paired.csv', 'checks.csv', 'init.csv'):
            write(candidate / name, read(candidate / name)[::-1])
        before = {name: (candidate / name).read_bytes() for name in TABLES}
        write_parity(DELIVERY, candidate, self.out)
        other = self.root / 'ordered'
        write_parity(DELIVERY, DELIVERY, other)
        for path in self.out.iterdir():
            self.assertEqual(path.read_bytes(), (other / path.name).read_bytes())
            self.assertTrue(all(r['regressed'] == 'False' and float(r['fufu_delta_ms']) == 0 for r in read(path)))
        self.assertEqual({p.name: p.read_bytes() for p in candidate.iterdir()}, before)
        with self.assertRaisesRegex(ValueError, 'separate'):
            write_parity(DELIVERY, candidate, self.out)
        with self.assertRaisesRegex(ValueError, 'separate'):
            write_parity(DELIVERY, candidate, candidate)

    def test_oldest_and_intermediate_results(self):
        rows = write_parity(RESULTS / '2026-12-14', NEXT, self.out)['parity.csv']
        fr1 = next(r for r in rows if r['case'] == 'FR1')
        self.assertAlmostEqual(fr1['base_fufu_over_layer'], 103.6981 / 6.793542)
        self.assertLess(fr1['fufu_over_base'], 1)

    def test_zero_phase_denominator_is_unavailable(self):
        candidate = self.copy_candidate()
        rows = read(candidate / 'paired.csv')
        rows[0].update(layer_open_ms='0', layer_close_ms='166.467222')
        write(candidate / 'paired.csv', rows)
        write_parity(BASE, candidate, self.out)
        opened = read(self.out / 'parity-phases.csv')[0]
        self.assertEqual((opened['metric'], opened['fufu_over_layer'], opened['behind']), ('open', '', 'True'))

    def test_rounded_ratio_one_can_still_be_behind(self):
        candidate = self.copy_candidate()
        rows = read(candidate / 'paired.csv')
        rows[-1].update(layer_total_ms='10', fufu_total_ms='10.000001', faster='LayerFS', fufu_over_layer='1')
        write(candidate / 'paired.csv', rows)
        write_parity(BASE, candidate, self.out)
        fr1 = read(self.out / 'parity.csv')[26]
        self.assertEqual((fr1['behind'], fr1['behind_both'], fr1['regressed']), ('True', 'False', 'True'))
        self.assertEqual(float(fr1['gap_ms']), 0.000001)

    def test_invalid_tables_rejected_before_writing(self):
        for name, index, column, value, expected in [
            ('checks.csv', 0, 'input_sha256', 'a' * 64, 'input_sha256'),
            ('checks.csv', 0, 'tree_sha256', 'b' * 64, 'tree_sha256'),
            ('checks.csv', -1, 'file_sha256', 'c' * 64, 'file_sha256'),
            ('checks.csv', -1, 'file_sha256', 'invalid', 'file_sha256'),
            ('checks.csv', 0, 'verified', 'layer', 'verified'),
            ('checks.csv', 0, 'size', '10k', 'checks.csv'),
            ('init.csv', 0, 'input_sha256', 'd' * 64, 'input_sha256'),
            ('init.csv', 0, 'layer_root', 'e' * 64, 'layer_root'),
            ('init.csv', 0, 'group', 'block1k', 'init.csv'),
            ('init.csv', 0, 'bytes', '1', 'bytes'),
            ('init.csv', 0, 'layer_operation_ms', '0', 'positive'),
            ('init.csv', 0, 'fufu_init_ms', 'inf', 'fufu_init_ms'),
            ('init.csv', 0, 'layer_operation_ms', '1', 'phases exceed'),
            ('init.csv', 0, 'layer_sampled_files', '0', 'verification counts'),
            ('init.csv', 0, 'fufu_operation_ms', '1', 'open plus init'),
            ('paired.csv', 0, 'case', 'X', 'paired.csv'),
            ('paired.csv', 0, 'layer_total_ms', '1', 'four-phase sum'),
            ('paired.csv', 0, 'fufu_over_layer', '2', 'fufu_over_layer'),
            ('paired.csv', 0, 'fufu_commit_ms', '', 'incomplete'),
            ('paired.csv', 0, 'fufu_prep_ms', '-1', 'fufu_prep_ms'),
            ('paired.csv', 0, 'fufu_incremental', '2', 'incremental'),
            ('paired.csv', 0, 'fufu_hashed', 'nan', 'fufu_hashed'),
            ('paired.csv', -1, 'layer_total_ms', 'NaN', 'layer_total_ms'),
            ('paired.csv', -1, 'fufu_open_ms', '0', 'FR1'),
            ('cycles.csv', 0, 'cycle', '2', 'cycles.csv'),
            ('cycles.csv', 1, 'scanned_dirs', '-1', 'scanned_dirs'),
            ('cycles.csv', 0, 'hashed', '2', 'W2 hashed'),
            ('cycles.csv', 0, 'incremental', 'False', 'W2 incremental'),
            ('cycles.csv', 0, 'changed_paths', '2', 'W2 changed_paths'),
            ('cycles.csv', 1, 'layer_commit_ms', '3.0', 'layer_commit_ms'),
            ('cycles.csv', 1, 'fufu_exec_ms', '1e500', 'fufu_exec_ms'),
        ]:
            with self.subTest(name=name, column=column, value=value):
                candidate = self.copy_candidate()
                rows = read(candidate / name)
                rows[index][column] = value
                write(candidate / name, rows)
                with self.assertRaisesRegex(ValueError, expected):
                    write_parity(BASE, candidate, self.out)
                self.assertFalse(self.out.exists())

    def test_incomplete_baseline(self):
        partial = self.copy_candidate()
        path = partial / 'checks.csv'
        write(path, read(path)[:-1])
        with self.assertRaisesRegex(ValueError, 'missing rows'):
            write_parity(partial, DELIVERY, self.out)
        self.assertFalse(self.out.exists())


if __name__ == '__main__':
    unittest.main()
