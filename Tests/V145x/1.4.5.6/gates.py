"""Recheck each 1.4.5.6 latency series independently from its portable TSV."""
import csv
from statistics import median
from evidence import here, save


def gates(tag, odd):
    with (here / (tag + '.tsv')).open() as stream:
        rows = list(csv.DictReader(stream, delimiter='\t'))
    expected = [(f'{tag}-{i}-{side}', t) for i in range(1, 8) for side in 'AB' for t in range(37, 46)]
    if [(r['tag'], int(r['tick'])) for r in rows] != expected or any(r['samples'] != '511' for r in rows):
        raise ValueError('Incomplete series ' + tag)
    for tick in range(37, 46):
        group = [r for r in rows if int(r['tick']) == tick]
        for field in ('total', 'tps', 'actions_per_s', 'p95_step', 'p95_total'):
            values = [float(r[field]) for r in group]
            a, b = values[::2], values[1::2]
            ratios = [y/x for x, y in zip(a, b)]
            ratio = median(ratios)
            delta = median(x-y for x, y in zip(a, b))
            ab, ba = (median(ratios[i::2]) for i in ((0,1) if odd=='AB' else (1,0)))
            faster = field in ('tps', 'actions_per_s')
            wins = sum(r>1 if faster else r<1 for r in ratios)
            if field == 'total':
                passed = tick != 40 or (ratio <= .8 and delta >= 100 and wins >= 5 and max(ab, ba) < 1)
            else:
                passed = ratio >= .95 if faster else ratio <= 1.05
            yield dict(series=tag, tick=tick, metric=field, a=median(a), b=median(b),
                       ratio=round(ratio, 6), delta=round(delta, 3), low=round(min(ratios), 6),
                       high=round(max(ratios), 6), ab=round(ab, 6), ba=round(ba, 6),
                       wins=wins, passed=passed)


def bank_gates(tag):
    with (here / (tag.lower() + '.tsv')).open() as stream:
        rows = list(csv.DictReader(stream, delimiter='\t'))
    expected = [f'{tag}-{i}-{side}' for i in range(1, 8) for side in 'AB']
    for model in ('SimpleDLS', 'Snapshot'):
        for mode in ('True', 'False'):
            group = [r for r in rows if r['model'] == model and r['enabled'] == mode]
            if [r['run'] for r in group] != expected:
                raise ValueError('Incomplete bank series ' + tag)
            for field in ('hold_ms', 'wake_ms', 'p95_wake_us'):
                values = [float(r[field]) for r in group]
                a, b = values[::2], values[1::2]
                ratio = median(y/x for x,y in zip(a,b))
                limit = 1.05 if field == 'p95_wake_us' else 1/.95
                yield dict(series=tag, model=model, enabled=mode, metric=field,
                           a=median(a), b=median(b), ratio=round(ratio, 6), passed=ratio <= limit)


if __name__ == '__main__':
    rows = list(gates('ForwardG', 'AB')) + list(gates('ReverseG', 'BA'))
    save('gates', rows)
    for row in rows:
        if not row['passed'] or row['tick']==40 and row['metric']=='total':
            print(row)
    if not all(row['passed'] for row in rows):
        raise SystemExit('Latency guards failed')
    bank = list(bank_gates('HeldG')) + list(bank_gates('HeldRepeatG'))
    save('bank-gates', bank)
    for row in bank:
        if not row['passed']:
            print(row)
    if not all(row['passed'] for row in bank):
        raise SystemExit('Bank guards failed')
