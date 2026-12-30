"""Separate process pairs for the .5 wake-up control."""
import sys
from statistics import median
from evidence import lines, save, scratch

tag, candidate, *args = sys.argv[1:]
baseline, = args or ['A']
rows = []
for i in range(1, 8):
    for side, binary in zip('AB', (baseline, candidate)):
        name = f'{tag}-{i}-{side}'
        base = scratch / name
        assert (base / 'exit.txt').read_text() == '0' and 'SIM_TEST_OK' in (base / 'player.log').read_text()
        assert (base / 'player.sha256').read_bytes() == (scratch / binary / 'player.sha256').read_bytes()
        data = lines(name, 'wake145')
        assert len(data) == 28
        for model in ('SimpleDLS', 'Snapshot'):
            for enabled in ('True', 'False'):
                group = [r for r in data if r['model']==model and r['mode']==enabled]
                assert [int(r['pair']) for r in group] == list(range(7))
                expected = '660b9faa3192b399' if model=='SimpleDLS' else '86fefba405a93919'
                assert all(r['samples']=='2048' and r['hash']==expected and r['pcg']=='3727739576'
                           for r in group)
                assert all((int(r['held'])>0)==(model=='SimpleDLS' and enabled=='True') for r in group)
                rows.append(dict(run=name, model=model, enabled=enabled, **{
                    k: median(float(r[k]) for r in group) for k in ('hold_ms','wake_ms','p95_wake_us')}))

save(tag.lower(), rows)
for model in ('SimpleDLS', 'Snapshot'):
    for enabled in ('True', 'False'):
        for field in ('hold_ms', 'wake_ms', 'p95_wake_us'):
            values = [r[field] for r in rows if r['model']==model and r['enabled']==enabled]
            a, b = values[::2], values[1::2]
            ratios = [y/x for x,y in zip(a,b)]
            print(model, enabled, field, median(a), median(b), round(median(ratios),5))
