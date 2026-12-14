"""Reconcile routing and PCG counts from the saved v1.3 idle trace. No new timings."""
from pathlib import Path
from collections import Counter
import csv
import hashlib
import json
from statistics import median

out = Path(__file__).resolve().parent
trace = out.parent / 'V13-Final-Order'
chips = out.parent / 'V13-Deadline-Frame/scratch/Projects/32-bit Computer/Chips'
defs = {}
for line in (trace / 'inputs.sha256').read_text(encoding='utf-8-sig').splitlines():
    digest, name = line.split(' ', 1)
    raw = (chips / name).read_bytes()
    if hashlib.sha256(raw).hexdigest() != digest:
        raise ValueError(name)
    d = json.loads(raw.decode('utf-8-sig'))
    defs[d['Name']] = d

widths, instances = Counter(), Counter()
def visit(name):
    instances[name] += 1
    if name not in defs:
        return
    d = defs[name]
    counts = Counter((t['PinOwnerID'], t['PinID']) for w in d['Wires'] for t in [w['TargetPinAddress']])
    widths.update(n for n in counts.values() if n > 1)
    for child in d['SubChips']:
        visit(child['Name'])

visit('32-bit ALU&Reg')
links = sum(n * count for n, count in widths.items())
targets = sum(widths.values())

# Reproduce SimulationRandom(1) and check PCG state advances independently.
def random_stream():
    m = 2147483647
    table = [0] * 56
    a, b = 161803398 - 1, 1
    table[55] = a
    for n in range(1, 55):
        table[n * 21 % 55] = b
        a, b = b, (a - b) % m
    for _ in range(4):
        for i in range(1, 56):
            table[i] = (table[i] - table[1 + (i + 30) % 55]) % m
    i, j = 0, 21
    while True:
        i, j = i % 55 + 1, j % 55 + 1
        table[i] = (table[i] - table[j]) % m
        yield table[i]

stream = random_stream()
draws = 0
with (trace / 'order.csv').open() as f:
    rows = [r for r in csv.DictReader(f) if r['scenario'] == 'idle']
for r in rows:
    # The first tick also draws from the outer generator to establish order.
    initial = next(stream)
    draws += 1
    while draws < int(r['draws']):
        next(stream)
        draws += 1
    for n in range(5000):
        if initial == int(r['pcg']):
            r['pcg_steps'] = n
            break
        initial = (initial * 747796405 + 2891336453) & 0xffffffff
    else:
        raise ValueError(r['tick'])

sample = rows[10:]
print('Verified inputs', len(defs), 'children', sum(instances.values())-1, 'CLOCK', instances['CLOCK'])
print('Sources per target', dict(sorted(widths.items())))
print('Targets', targets, 'links', links, 'extra drivers', links - targets)
print('Observed PCG steps', Counter(r['pcg_steps'] for r in sample))
print('Ticks', sample[0]['tick'], 'to', sample[-1]['tick'], 'count', len(sample))
for field in ('ranks', 'event_ops', 'links', 'us'):
    vals = [float(r[field]) for r in sample]
    print(field, 'min', min(vals), 'median', median(vals), 'max', max(vals))
print('Multi-driver routes / all links', round(100 * links * len(sample) / sum(int(r['links']) for r in sample), 2), '% (counts, not time)')
