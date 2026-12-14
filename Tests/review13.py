"""Match each flagged paired comparison to three separate ablation runs."""
import csv
from pathlib import Path
from statistics import median

root = Path(__file__).resolve().parent
paired = root / 'V13-Regression'
runs = [root / ('V13-' + name) for name in ('Controls', 'Sparse', 'Deadline')]

def read(path):
    with path.open(newline='', encoding='utf-8-sig') as stream:
        return list(csv.DictReader(stream))

# A faster option in a different workload is only a lead for further testing.
for name, keys in (('windows', ['model', 'chip']), ('variants', ['model', 'fixture', 'seed', 'activity']),
                   ('pack13', ['width', 'activity'])):
    def hashes(folder):
        return {tuple(r[k] for k in keys + ['variant', 'rep']): r['hash']
                for r in read(folder / (name + '.csv'))}
    reference = hashes(runs[0])
    for folder in runs[1:]:
        if hashes(folder) != reference:
            raise ValueError((name, folder, 'cross-build hash mismatch'))
    print(name, len(reference), 'matched across builds')

windows = [{(r['model'], r['chip'], r['variant']): (float(r['median_tps']), float(r['median_p95_window_us']))
            for r in read(folder / 'windows-summary.csv')} for folder in runs]
with (paired / 'review.csv').open('w', newline='') as f:
    out = csv.writer(f)
    out.writerow(['model','chip','baseline','paired_tps_pct','paired_p95_pct','option',
                  'controls_tps_pct','sparse_tps_pct','deadline_tps_pct','worst_p95_pct','assessment'])
    for r in read(paired / 'final-comparison.csv'):
        if r['review'] != '1':
            continue
        key = ('Snapshot' if r['stage'].endswith('snapshot') else 'SimpleDLS', r['chip'])
        options = []
        for switch in ('noShare','noConflicts','noEvents','noNative'):
            ratios = []
            tails = []
            for data in windows:
                tps, p95 = data[key + (switch,)]
                base, tail = data[key + ('default',)]
                ratios.append(round(100 * (tps / base - 1), 2))
                tails.append(round(100 * (p95 / tail - 1), 2))
            options.append((min(ratios) > 5 and max(tails) <= 5, median(ratios), switch, ratios, max(tails)))
        lead, _, switch, ratios, tail = max(options)
        out.writerow([*key, r['baseline'], r['delta_pct'], r['delta_p95_pct'], switch, *ratios,
                      tail, 'retest_on_paired_trace' if lead else 'no_consistent_win'])
