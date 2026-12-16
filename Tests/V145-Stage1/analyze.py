"""Validate against the existing ALU program and traces. No Unity installation required."""
from collections import defaultdict
from pathlib import Path
from statistics import median
import csv, math, sys

base=Path(__file__).resolve().parent
partial='--partial' in sys.argv
def read(p):
    with p.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def write(name,rows):
    if not rows:return
    with (base/name).open('w',encoding='utf-8',newline='') as f:
        output=csv.DictWriter(f,fieldnames=list(rows[0]))
        output.writeheader()
        output.writerows(rows)

runs=[]
profiles=[]
traces={}
groups=defaultdict(list)
for p in sorted(base.glob('*/reference.txt')):
    d=p.parent
    if partial and not (d/'device.txt').is_file():continue
    ref=base.parent/'V14-ALU'/p.read_text().strip()
    assert (ref/'program.csv').read_bytes()==(d/'program.csv').read_bytes(),d
    actual=read(d/'samples.csv')
    expected=read(ref/'samples.csv')
    assert len(actual)==len(expected)==1296,d
    for a,b in zip(actual,expected):
        assert all(a[k]==b[k] for k in b if k!='stamp'),(d,a,b)
    start,end=actual[168],actual[-8]
    assert (int(start['step']),int(end['step']))==(948,7220)
    ticks=int(end['tick'])-int(start['tick'])
    assert ticks==6272*int((d/'run.txt').read_text().split()[1])
    frequency=int((d/'device.txt').read_text().split()[0])
    left,right=int(start['stamp']),int(end['stamp'])
    seconds=(right-left)/frequency
    frames=[(int(r['stamp']),int(r['rendered'])) for r in read(d/'frames.csv') if left<=int(r['stamp'])<=right]
    assert all(b[1]==a[1]+1 for a,b in zip(frames,frames[1:])),d
    intervals=sorted((b[0]-a[0])*1000/frequency for a,b in zip(frames,frames[1:]))
    fps=(frames[-1][1]-frames[0][1])*frequency/(frames[-1][0]-frames[0][0])
    mode,scenario,variant,*repeat=d.name.split('-')
    row=dict(run=d.name,ticks=ticks,seconds=round(seconds,6),tps=round(ticks/seconds,2),
        fps=round(fps,2),p99_ms=round(intervals[math.ceil(.99*len(intervals))-1],3),max_ms=round(intervals[-1],3),
        ops_s='' if scenario=='Held' else round(224/seconds,3),trace_rows=len(actual))
    runs.append(row)
    if mode=='Speed':
        groups[scenario,variant].append(row)
        continue
    counters=read(d/'events.csv')[0]
    assert int(counters['ticks'])==ticks
    assert traces.setdefault(scenario,counters['hash'])==counters['hash'],d
    leaves=read(d/'occupancy.csv')
    visits=sum(int(r['visits']) for r in leaves)
    at_entry=sum(int(r['visits'])*int(r['ready']) for r in leaves)
    full=sum(int(r['visits']) for r in leaves if r['ready']==r['capacity'])
    dense=sum(int(r['visits']) for r in leaves if int(r['ready'])>=8)
    profiles.append(dict(run=d.name,**counters,visits=visits,full=full,ready8_or_more=dense,
        mean_at_entry=round(at_entry/visits,3) if visits else '',
        mean_processed=round(int(counters['operations'])/visits,3) if visits else ''))
summary=[]
for (scenario,variant),items in sorted(groups.items()):
    def mid(k):return median(r[k] for r in items)
    original=groups.get((scenario,'old'),[])
    pairs=[a['tps']/b['tps'] for a,b in zip(items,original)]
    summary.append(dict(scenario=scenario,variant=variant,n=len(items),
        tps=round(mid('tps'),2),min_tps=min(r['tps'] for r in items),max_tps=max(r['tps'] for r in items),
        paired_pct=round(100*(median(pairs)-1),2) if pairs else '',fps=round(mid('fps'),2),
        max_ms=max(r['max_ms'] for r in items),ops_s='' if scenario=='Held' else round(mid('ops_s'),2)))
write('runs.csv',runs)
write('profiles.csv',profiles)
write('summary.csv',summary)
print('Traces matched:',len(runs),'runs,',sum(r['trace_rows'] for r in runs),'rows')
if not partial:
    assert len(groups)==8 and all(len(group)==(2 if key[1]=='bus' else 3) for key,group in groups.items())
    for scenario in ('Held','Short','Mix'):
        for variant in ('old','new'):
            assert any(p['run']=='Profile-'+scenario+'-'+variant for p in profiles)
        a=next(p for p in profiles if p['run']=='Profile-'+scenario+'-new')
        b=next(p for p in profiles if p['run']=='Combined-'+scenario+'-new')
        assert all(a[k]==b[k] for k in a if k!='run'),(a,b)
        assert read(base/str(a['run'])/'occupancy.csv')==read(base/str(b['run'])/'occupancy.csv')
    cost=read(base/'FinalBus/cost145.csv')
    assert len(cost)==14 and len({r['hash'] for r in cost})==1
    ratios=[]
    for i in range(7):
        pair={r['local']:int(r['elapsed']) for r in cost if int(r['round'])==i}
        ratios.append(pair['False']/pair['True'])
    print('Queue cost test: paired median TPS change %.2f%%' % (100*(median(ratios)-1)))
    for name in ['07.trace','07-snapshot.trace']:
        actual=(base/'FinalAudit'/name).read_text().splitlines()
        assert actual==(base.parent/'V14-FinalAudit'/name).read_text().splitlines()
        print(name,len(actual),'matching rows')
