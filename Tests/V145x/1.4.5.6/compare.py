"""Validate raw paired driver traces and export absolute timings in microseconds."""
import argparse
import csv
from math import ceil
from pathlib import Path
from statistics import median

here = Path(__file__).resolve().parent
scratch = here / 'scratch'


def read(tag, build, samples=31):
    path = scratch / tag
    if (path / 'exit.txt').read_text() != '0' or 'SIM_TEST_OK' not in (path / 'player.log').read_text():
        raise ValueError(tag)
    if (path / 'player.sha256').read_bytes() != (scratch / build / 'player.sha256').read_bytes():
        raise ValueError('Wrong build ' + tag)
    with (path / 'drivers145.csv').open() as stream:
        rows = list(csv.DictReader(stream))
    if samples <= 0 or [(int(r['run']), int(r['tick'])) for r in rows] != [
            (i, t) for i in range(samples) for t in range(37, 46)]:
        raise ValueError('Wrong workload ' + tag)
    if 'Stopwatch=10000000 ' not in (path / 'machine.txt').read_text():
        raise ValueError('Timer ' + tag)
    return rows


def metrics(rows, tick):
    def times(field):
        return sorted(int(r[field]) / 10 for r in rows if int(r['tick']) == tick)
    result = {key: median(times(key)) for key in ('open', 'first', 'apply', 'step', 'total',
                                                  'refresh', 'reset', 'bind', 'prefix')}
    steps = times('step')
    for key in ('step', 'total'):
        result['p95_' + key] = times(key)[ceil(len(steps)*0.95)-1]
    result['tps'] = round(len(steps)*1e6 * (128 if tick == 45 else 1) / sum(steps), 1)
    if len(steps) != 31:
        result['samples'] = len(steps)
        result['actions_per_s'] = round(len(steps)*1e6 / sum(times('total')), 1)
    for key in ('ordered', 'executed', 'copied', 'passes', 'binds'):
        result[key] = max(int(r[key]) for r in rows if int(r['tick']) == tick)
    return result


def compare(tag, a, b, n, samples=31):
    runs = []
    for i in range(1, n + 1):
        names = [f'{tag}-{i}-{side}' for side in 'AB']
        for file in ('inputs.sha256', 'machine.txt'):
            if (scratch / names[0] / file).read_bytes() != (scratch / names[1] / file).read_bytes():
                raise ValueError(file)
        flags = [(scratch / name / 'command.txt').read_text().split('-driverBench145')[-1].split('-logFile')[0]
                 for name in names]
        if flags[0] != flags[1]:
            raise ValueError('Different measurement options')
        pair = [read(name, build, samples) for name, build in zip(names, (a, b))]
        for x, y in zip(*pair):
            for key in ('hash', 'metadata', 'pcg', 'draws'):
                if not x[key] or x[key] != y[key]:
                    raise ValueError((names, x['run'], x['tick'], key))
            if x['tick'] in ('40', '41') and x['ordered'] != '4097':
                raise ValueError('Baseline path')
            if y['tick'] in ('40', '41', '42') and (y['ordered'] != '0' or int(y['executed']) > 3):
                raise ValueError('Candidate path')
        for name, rows in zip(names, pair):
            for t in range(37, 46):
                runs.append(dict(tag=name, tick=t, **metrics(rows, t)))
    with (here / (tag + '.tsv')).open('w', newline='') as stream:
        writer = csv.DictWriter(stream, runs[0], delimiter='\t', lineterminator='\n')
        writer.writeheader()
        writer.writerows(runs)
    print('tick metric A B B/A A-B min max wins odd even')
    for t in range(37, 46):
        fields = ('total', 'p95_total', 'step', 'p95_step', 'tps', 'apply')
        if samples != 31:
            fields += ('actions_per_s',)
        for field in fields + (('open','first') if t==37 else ()):
            values = [r[field] for r in runs if r['tick'] == t]
            a, b = values[::2], values[1::2]
            if not all(a):
                continue
            ratios = [y/x for x, y in zip(a, b)]
            print(t, field, *(round(x, 5) for x in (
                median(a), median(b), median(ratios), median(x-y for x, y in zip(a, b)),
                min(ratios), max(ratios), sum(r > 1 if field in ('tps', 'actions_per_s') else r < 1 for r in ratios),
                median(ratios[::2]), median(ratios[1::2]))))


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('tag')
    parser.add_argument('a')
    parser.add_argument('b')
    parser.add_argument('-n', type=int, default=7)
    parser.add_argument('--samples', type=int, default=31)
    compare(**vars(parser.parse_args()))
