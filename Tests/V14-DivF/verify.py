"""Check the fixtures, capture the wiring anomaly, and validate the hold experiment."""
import csv, json, hashlib
from pathlib import Path
from collections import Counter
from prepare import work,root,sha,revs
chip='Chips/32-bit DivF.json'
for line in (root/'inputs.sha256').read_text(encoding='utf8').splitlines():
    digest,name=line.split(' ',1)
    assert sha(work/'inputs'/name)==digest
    if name.startswith('Chips/'):
        for folder in [p for p in root.iterdir() if p.is_dir() and (p/'ticks.csv').exists()]:
            f=folder/'scratch/Projects/32-bit Computer'/name
            if name==chip and folder.name=='control-original':
                assert sha(f)==sha(work/'counterfactual'/name)
            else:
                assert sha(f)==digest,(folder,name)
print('Verified input files for all completed runs')
orig=json.loads((work/'inputs'/chip).read_bytes())
alt=json.loads((work/'counterfactual'/chip).read_bytes())
removed=orig['Wires'].pop(330)
for edge in orig['Wires']:
    if edge['ConnectedWireIndex']>330:edge['ConnectedWireIndex']-=1
assert orig==alt
print('Single branch removed in control:',removed['SourcePinAddress'],removed['TargetPinAddress'])
for name in ['hold','control']:
    with (root/(name+'-original')/'bus.csv').open() as f:
        rows=list(csv.DictReader(f))
    assert len(rows)==24
    results=Counter()
    for r in rows:
        assert (int(r['result16']),int(r['result8']))==(12,0)
        v=int(r['b8'])
        assert v in (0,12) and v==int(r['adder_result8'])
        assert int(r['quotient'])==((0xffffffff+(v<<8))&0xffffffff) and int(r['remainder'])==0
        results[v]+=1
    print(name,dict(results))
    if name=='control':assert results[0]==24
with (root/'players.sha256').open('w',encoding='utf8') as out:
    for version in revs:
        for build in (['Builds','Hold'] if version=='original' else ['Builds']):
            folder=work/version/build
            for item in ['Test.exe','Test_Data/Managed/DLS.dll','Test_Data/Plugins/x86_64/lib_burst_generated.dll']:
                f=folder/item
                if f.exists():print(sha(f),f.relative_to(root).as_posix(),file=out)
