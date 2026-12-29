"""Record exact binary and input hashes, validate the two build configurations."""
from hashlib import sha256
from buses import HERE,local,previous,measure
from alu import run


def digest(file):
    return sha256(file.read_bytes()).hexdigest()


def contents(base):
    return {name:h for h,name in (s.split(' ',1) for s in (base/'source.sha256').read_text().splitlines())}


def verify():
    for source,name in [('Guard/held145.csv','guard'),('Bank/wake145.csv','wake')]:
        measure.save(name,measure.rows(HERE/'scratch'/source))
    assert digest(local('A')/'source.sha256')==digest(previous/'source.sha256')
    assert digest(local('Final')/'source.sha256')==digest(local('Release')/'source.sha256')
    assert digest(local('BP')/'source.sha256')==digest(local('Final')/'source.sha256')
    for tag in ('B','BT'):
        a,b=contents(local('Final')),contents(local(tag))
        assert a.keys()==b.keys()
        assert all(a[k]==b[k] or k.endswith(('/SimulationTests.cs','/HeldChecks145.cs')) for k in a)
    target=run.ROOT/'Builds/v1.4.5.5'
    run.manifest(HERE/'release.manifest',target)
    assert (HERE/'release.manifest').read_bytes()==(local('Release')/'release.sha256').read_bytes()
    lib=(target/'OptDLS_Data/Managed/DLS.dll').read_bytes()
    assert all(name in lib for name in (b'HeldBusTick',b'CanHoldBuses',b'RunBoundFeedback',b'BindSubscribers'))
    assert all(name not in lib for name in (b'SimulationTests',b'AluProbe',b'AluMetrics',b'FrameProbe',b'HeldBusTicks'))
    builds=[]
    for tag in ('A','AP2','ST','B','BT','BP','Final','Release'):
        folder=previous if tag=='ST' else local(tag)
        manifest=folder/'player.sha256'
        hashes=dict(line.split(' ',1)[::-1] for line in manifest.read_text().splitlines())
        builds.append(dict(tag=tag,source=digest(folder/'source.sha256'),manifest=digest(manifest),
                           dll=hashes['OptDLS_Data/Managed/DLS.dll'],exe=hashes['OptDLS.exe']))
    measure.save('builds',builds)
    for mode in ('All','Sync'):
        for file in ('bus145.csv','bus-edit145.csv','feedback145.csv','latch145.csv','transfers145.csv',
                     'route-check.csv'):
            assert digest(local(mode)/file)==digest(previous.parent/'All'/file),file
        # Mixed.Calls counts kernel entries, including time-budget resumptions.
        old=measure.rows(previous.parent/'All/extensions145.csv')
        for a,b in zip(old,measure.rows(local(mode)/'extensions145.csv'),strict=True):
            x,y=int(a.pop('mixed_calls')),int(b.pop('mixed_calls'))
            assert a==b and (x>0)==(y>0)
            if x!=y:
                print(mode,a,x,y)
    for file in ('07.trace','07-snapshot.trace'):
        assert digest(local('Audit')/file)==digest(run.ROOT/'Tests/V145-Release/AuditRC3'/file),file
    assert digest(local('Scalar')/'checks14.csv')==digest(local('Auto')/'checks14.csv')
    print(digest(HERE/'release.manifest'))


if __name__=='__main__':
    if not __debug__:
        raise SystemExit('Assertions required')
    verify()
