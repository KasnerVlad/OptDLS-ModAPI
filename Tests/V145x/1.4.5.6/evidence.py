"""Store repeatable build identifiers and the non-timing parts of acceptance."""
from hashlib import sha256
import csv
import sys
from statistics import median
from math import ceil
from compare import scratch, here, read, metrics
sys.path.insert(0, str(here.parent))
import run


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def save(name, records):
    rows = list(records)
    with (here / (name + '.tsv')).open('w', newline='', encoding='utf8') as out:
        writer = csv.DictWriter(out, rows[0], delimiter='\t', lineterminator='\n')
        writer.writeheader()
        writer.writerows(rows)


def lines(tag, name):
    with (scratch / tag / (name + '.csv')).open() as stream:
        return list(csv.DictReader(stream))


def build(tag):
    folder = scratch / tag
    manifest = folder / 'player.sha256'
    hashes = dict(line.split(' ', 1)[::-1] for line in manifest.read_text().splitlines())
    return dict(tag=tag, source=digest(folder / 'source.sha256'), manifest=digest(manifest),
                dll=hashes['OptDLS_Data/Managed/DLS.dll'], exe=hashes['OptDLS.exe'])


def stages():
    for tag in ('StagesOn', 'StagesOff', 'Isolated', 'Compact', 'CompactOff2'):
        path = scratch / tag
        assert (path / 'exit.txt').read_text() == '0' and 'SIM_TEST_OK' in (path / 'player.log').read_text()
        assert digest(path / 'player.sha256') == digest(scratch / 'Probe/player.sha256')
        data = lines(tag, 'port-stages145')
        for tick in ('39', '43', '44'):
            rows = [r for r in data if r['tick'] == tick]
            assert [int(r['run']) for r in rows] == list(range(91))
            for r in rows:
                r['step'] = int(r['total']) - int(r['apply'])
                assert r['step'] == sum(int(r[k]) for k in ('entry','tick_body','rotate','stamp','exit'))
            rows.sort(key=lambda r: r['step'])
            for field in ('apply','entry','tick_body','rotate','stamp','exit','step','total'):
                us = [int(r[field])/10 for r in rows]
                yield dict(tag=tag, tick=tick, metric=field, median_us=median(us),
                           p95_us=sorted(us)[ceil(.95*len(us))-1],
                           mean_slowest_10_steps_us=round(sum(us[-10:])/10, 3),
                           mixed=sum(r['mixed']=='True' for r in rows))


def verify():
    previous = here.parent / '1.4.5.5/scratch/All'
    save('stages', stages())
    for mode in ('AllD', 'Sync', 'FullE', 'SyncE', 'DefaultF', 'OptF', 'SyncF', 'DefaultG', 'SyncG', 'OffG'):
        for file in ('bus145.csv', 'bus-edit145.csv', 'feedback145.csv', 'latch145.csv',
                     'transfers145.csv', 'route-check.csv'):
            assert digest(scratch / mode / file) == digest(previous / file), file
        with (previous / 'extensions145.csv').open() as stream:
            for a, b in zip(csv.DictReader(stream), lines(mode, 'extensions145'), strict=True):
                x, y = int(a.pop('mixed_calls')), int(b.pop('mixed_calls'))
                assert a == b and (x > 0) == (y > 0)
    states = ('model', 'neighbours', 'conflicts', 'reverse', 'command', 'source', 'add', 'pcg', 'hash')
    main = lines('DefaultG', 'local-drivers145')
    assert len(main) == 1056
    for variant in ('AllD', 'Sync', 'SerialD', 'DisabledD', 'FullE', 'SyncE', 'SerialE', 'OffE',
                    'DefaultF', 'OptF', 'OffF', 'SyncF', 'SerialF', 'LocalG', 'OffG', 'SyncG', 'SerialG'):
        for a, b in zip(main, lines(variant, 'local-drivers145'), strict=True):
            assert all(a[k] == b[k] for k in states), (a, b)
    save('drivers', main)
    traces = []
    for tag, ordered in [('DefaultF', '4097'), ('OptF', '0'), ('DefaultG', '0'), ('OffG', '4097')]:
        for r in lines(tag, 'ordered-storage145'):
            if r['size'] == '4097' and int(r['tick']) >= 39:
                if r['mode'] == '2' and r['tick'] in ('40', '41'):
                    assert r['ordered'] == ordered
                traces.append(dict(tag=tag, **r))
    save('trace', traces)
    for x, y in zip(read('Pilot', 'A'), read('HistoryG', 'G'), strict=True):
        assert all(x[k] == y[k] for k in ('hash', 'metadata', 'pcg', 'draws'))
        if y['tick'] in ('40', '41', '42'):
            assert y['ordered'] == '0' and int(y['executed']) <= 3
    for x, y in zip(read('Pilot', 'A'), read('PathF', 'F'), strict=True):
        assert all(x[k] == y[k] for k in ('hash', 'metadata', 'pcg', 'draws'))
        if y['tick'] in ('40', '41', '42'):
            assert y['ordered'] == '0' and int(y['executed']) <= 3
    save('profile', (dict(tag=tag, tick=t, **metrics(read(tag, binary), t))
                     for tag, binary in [('Profile', 'A'), ('Pilot', 'A'), ('ProfileD', 'D'), ('ProfileE', 'E')]
                     for t in range(37, 46)))
    for suffix in ('', 'E', 'F', 'G'):
        for file in ('07.trace', '07-snapshot.trace'):
            assert digest(scratch / ('Audit'+suffix) / file) == digest(run.ROOT / 'Tests/V145-Release/AuditRC3' / file)
        assert digest(scratch / ('Scalar'+suffix) / 'checks14.csv') == digest(scratch / ('Auto'+suffix) / 'checks14.csv')
    wake = []
    for a, b in zip(lines('BankA', 'wake145'), lines('BankD', 'wake145'), strict=True):
        assert all(a[k] == b[k] for k in ('model','mode','pair','samples','hash','pcg'))
        wake.extend([dict(tag='A', **a), dict(tag='D', **b)])
    save('wake', wake)
    assert digest(scratch / 'D/source.sha256') == digest(scratch / 'Release/source.sha256')
    assert digest(scratch / 'E/source.sha256') == digest(scratch / 'ReleaseE/source.sha256')
    assert digest(scratch / 'F/source.sha256') == digest(scratch / 'ReleaseF/source.sha256')
    assert digest(scratch / 'G/source.sha256') == digest(scratch / 'ReleaseG/source.sha256')
    save('builds', [build(tag) for tag in ('A', 'D', 'Release', 'E', 'ReleaseE', 'F', 'ReleaseF',
                                          'Probe', 'BaseG', 'G', 'ReleaseG')])
    target = run.ROOT / 'Builds/v1.4.5.6'
    manifest = here / 'release.manifest'
    if not manifest.exists():
        run.manifest(manifest, target)
    assert digest(manifest) == digest(scratch / 'ReleaseG/release.sha256')
    for line in manifest.read_text().splitlines():
        expected, name = line.split(' ', 1)
        assert digest(target / name) == expected, name
    lib = (target / 'OptDLS_Data/Managed/DLS.dll').read_bytes()
    assert all(name in lib for name in (b'TryInputLeaf', b'UpdateDriverBus', b'HeldBusTick', b'RunBoundFeedback', b'BindSubscribers'))
    assert all(name not in lib for name in (b'SimulationTests', b'ProfileDrivers', b'FrameProbe', b'HeldBusTicks'))
    print(digest(manifest))


if __name__ == '__main__':
    if not __debug__:
        raise SystemExit('Assertions required')
    verify()
