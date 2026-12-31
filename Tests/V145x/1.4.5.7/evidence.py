"""Verify edit traces and package the portable tables for 1.4.5.7."""
from compare import scratch, here, check, read, save, summaries
import csv
from hashlib import sha256
from pathlib import Path
import argparse


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def build(tag):
    base = scratch/tag
    assert (base/'exit.txt').read_text().strip()=='0'
    manifest = base/'player.sha256'
    hashes = dict(line.split(' ',1)[::-1] for line in manifest.read_text().splitlines())
    return dict(tag=tag, source=digest(base/'source.sha256'), manifest=digest(manifest),
                dll=hashes['OptDLS_Data/Managed/DLS.dll'],exe=hashes['OptDLS.exe'])


def done(tag, binary):
    base=scratch/tag
    assert (base/'exit.txt').read_text().strip()=='0'
    assert 'SIM_TEST_OK' in (base/'player.log').read_text(encoding='utf8')
    assert digest(base/'player.sha256')==digest(scratch/binary/'player.sha256')
    return base


def diagnostics():
    runs={'ProfileMixed':'Reference','PilotMixed':'Reference','Pilot6':'A6','LocalD':'D','PureD':'D',
          'SyncMixed':'Reference','SyncD':'D','LargeMixed':'Reference','LargeD':'D','LargeSyncD':'D'}
    runs.update(dict.fromkeys(['ProfileE','PureE','SyncE','LargeE','LargeSyncE'],'E'))
    data={t:read(t,b) for t,b in runs.items()}
    for a,b,n in [('PilotMixed','LocalD',19),('Pilot6','PureD',17),('SyncMixed','SyncD',11),
                  ('LargeMixed','LargeD',5),('LargeMixed','LargeSyncD',5),
                  ('PilotMixed','ProfileE',19),('Pilot6','PureE',17),('SyncMixed','SyncE',11),
                  ('LargeMixed','LargeE',5),('LargeMixed','LargeSyncE',5)]:
        print(a,b,check(data[a],data[b],n))
    save('stages',(row for name,rows in data.items() for row in summaries(name,rows)))
    save('builds',map(build,['A6','Reference','B','C','D','E']))
    verify_journal('CommandsD','D','journal')
    verify_journal('CommandsE','E','journalE')


def verify_journal(tag,binary,name):
    with (done(tag,binary)/'journal145.csv').open() as f:
        journal=list(csv.DictReader(f))
    assert len(journal)==346
    assert sum(row['phase']=='rollback' for row in journal)==2
    assert sum(row['phase']=='batch' for row in journal)==2
    save(name,journal)


def regression(binary):
    previous=here.parent/'1.4.5.6/scratch/DefaultG'
    base=done('Full'+binary,binary)
    for name in ['bus145','bus-edit145','feedback145','latch145','transfers145','route-check']:
        assert digest(base/(name+'.csv'))==digest(previous/(name+'.csv')),name
    with (previous/'extensions145.csv').open() as a,(base/'extensions145.csv').open() as b:
        for x,y in zip(csv.DictReader(a),csv.DictReader(b),strict=True):
            assert (int(x.pop('mixed_calls'))>0)==(int(y.pop('mixed_calls'))>0) and x==y
    with (base/'journal145.csv').open() as a,(done('Forced'+binary,binary)/'journal145.csv').open() as b:
        for x,y in zip(csv.DictReader(a),csv.DictReader(b),strict=True):
            x.pop('local')
            assert y.pop('local')=='0' and x==y
    for f in ['07.trace','07-snapshot.trace']:
        assert digest(done('Audit'+binary,binary)/f)==digest(here.parents[1]/'V145-Release/AuditRC3'/f)
    for path in ['Auto','Scalar']:
        assert digest(done('AutoRetryE' if path=='Auto' and binary=='E' else path+binary,binary)/'checks14.csv')==digest(previous.parent/'AutoG/checks14.csv')
    print(binary,'regression OK')


def final_checks(binary,opening,smoke):
    from statistics import median
    x,y=read('PilotMixed','Reference'),read(smoke,binary)
    check(x,y,19)
    assert all(r['local']=='1' for r in y if r['edit']=='True')
    with (done(opening,binary)/'shared-open.csv').open() as f:
        rows=list(csv.DictReader(f))
    assert len(rows)==44
    for a,b in zip(rows[::2],rows[1::2]):
        assert a['fast']!=b['fast'] and all(a[k]==b[k] for k in ('model','trial','hash'))
    for model in ['SimpleDLS','Snapshot']:
        for fast in ['False','True']:
            group=[r for r in rows if r['model']==model and r['fast']==fast]
            print(model,fast,*[median(float(r[k]) for r in group) for k in ('compile','prepare','step','total','heap')])
    save('opening',rows)
    regression(binary)


def release(tag,tests):
    assert build(tag)['source']==build(tests)['source']
    target=here.parents[2]/'Builds/v1.4.5.7'
    manifest=scratch/tag/'release.sha256'
    assert digest(manifest)==build(tag)['manifest']
    for row in manifest.read_text().splitlines():
        expected,name=row.split(' ',1)
        assert digest(target/name)==expected,name
    library=(target/'OptDLS_Data/Managed/DLS.dll').read_bytes()
    assert all(k in library for k in [b'SharedRefusal',b'RelinkSources',b'TrySharedStep'])
    assert all(k not in library for k in [b'SimulationTests',b'SharedChecks',b'SharedPublished'])
    (here/'release.manifest').write_bytes(manifest.read_bytes())
    save('delivery',map(build,[tests,tag]))
    print(digest(manifest))


if __name__=='__main__':
    p=argparse.ArgumentParser()
    p.add_argument('--regression',action='store_true')
    p.add_argument('--release',nargs=2)
    p.add_argument('--final',nargs=3)
    args=p.parse_args()
    diagnostics()
    if args.regression:
        for binary in ['D','E']: regression(binary)
    if args.final: final_checks(*args.final)
    if args.release: release(*args.release)
