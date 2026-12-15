"""Break down wall times using the same post-latch timestamps as verify.py."""
from verify import here,rows,save,analyze,mask
from statistics import median
from hashlib import sha256
import sys
def phase_cost(d):
    mode,h,n=(d/'run.txt').read_text().split()
    data=[{k:int(v) for k,v in row.items()} for row in rows(d/'samples.csv')]
    freq=int((d/'device.txt').read_text().split()[0])
    start=8*(4 if mode=='mix' else 1)
    used=data[8+5*start:-7]
    assert len(used)%5==1
    spans=[(b['stamp']-a['stamp'])*1e3/freq for a,b in zip(used,used[1:])]
    steps=['read_A','read_B','compute','stage_result_flags','store']
    for i,name in enumerate(steps):
        values=spans[i::5]
        yield dict(trial=d.name,phase=name,count=len(values),avg_ms=round(sum(values)/len(values),4),p50_ms=round(median(values),4),wall_pct=round(100*sum(values)/sum(spans),3))
def digest(p):
    return sha256(p.read_bytes()).hexdigest()
def audit():
    source=here/'scratch/project'
    rel=here.parent/'V14-Release/sources.sha256'
    diff=[]
    for line in rel.read_text(encoding='utf-8-sig').splitlines():
        h,k=line.split('  ',1)
        if digest(source/k)!=h:diff.append(k)
    print('Modified copy against v1.4',diff)
    a=(here/'original.sha256').read_text().splitlines()
    b=(here/'fixture.sha256').read_text().splitlines()
    assert [x.split('  ',1)[1] for x,y in zip(a,b,strict=True) if x!=y]==['Chips/32-bit ALU&Reg.json']
    if len(sys.argv)>1:
        for line in a:
            h,k=line.split('  ',1)
            assert digest(__import__('pathlib').Path(sys.argv[1])/k)==h,k
        print('Original inputs unchanged',len(a))
    files=[source/k for k in diff]+[source/'Assets/Scripts/Simulation/AluProbe.cs',source/'Builds/v1.4/OptDLS.exe',source/'Builds/v1.4/OptDLS_Data/Managed/DLS.dll']
    with (here/'instrumented.sha256').open('w') as stream:
        for f in files:print(digest(f),f.relative_to(source).as_posix(),sep='  ',file=stream)
if __name__=='__main__':
    audit()
    trials=rows(here/'trials.csv')
    costs=[row for trial in trials for row in phase_cost(here/trial['trial'])]
    save(here/'phases.csv',costs)
    for mode in ['M4','M16','M250','F250']:
        print(mode,[(row['phase'],median(r['wall_pct'] for r in costs if r['trial'].startswith(mode+'-') and r['phase']==row['phase'])) for row in costs[:5]])
    for label in ['M','F']:
        hashes={digest(here/t['trial']/'verified.csv') for t in trials if t['trial'].startswith(label)}
        print('Unique result traces (including flags)',label,len(hashes))
    report=[]
    for row in rows(here/'Registers/samples.csv')[-15:]:
        r=int(row['regAddr'])
        report.append(dict(address=f'{r:X}',written=hex(0x98763410+r),read=hex(int(row['value'])),z=int(row['z'])))
    save(here/'registers.csv',report)
