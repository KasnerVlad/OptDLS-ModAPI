"""Validate one candidate without changing raw measurements."""
from pathlib import Path
import csv, hashlib, math, sys
from statistics import median
from collections import defaultdict
base=Path(__file__).resolve().parent
repo=base.parents[1]
prefix=sys.argv[1] if len(sys.argv)>1 else 'RC4'
def read(path):
    with path.open(encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))
def save(name,rows):
    if not rows:return
    with (base/(prefix+'-'+name+'.csv')).open('w',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,fieldnames=rows[0].keys())
        w.writeheader()
        w.writerows(rows)
def pct(a,p):return sorted(a)[math.ceil(len(a)*p/100)-1]
def digest(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def verify():
    stage='Routing' if prefix=='RC4' else prefix
    checks=base/(stage+'Check')
    audit=base/(stage+'Audit')
    for d in [audit,checks,base/(stage+'14')]:
        assert 'SIM_TEST_OK' in (d/'player.log').read_text(errors='replace'),d
    for trace in ['07.trace','07-snapshot.trace']:
        assert digest(audit/trace)==digest(base.parent/'V145-Release/AuditRC3'/trace)
        print(trace,len((audit/trace).read_text().splitlines()))
    for p in ['previous','release','archive']:
        rows=(base.parent/'V145-Release'/(p+'.sha256')).read_text(encoding='utf-8-sig').splitlines()
        for line in rows:
            h,f=line.split('  ',1)
            assert digest(repo/f)==h.lower(),f
        print('preserved',p,len(rows))
    for name in ['direct145','feedback145','layout145','sections145','sparse145']:
        assert read(checks/(name+'.csv'))
    grouped=defaultdict(list)
    for r in read(checks/'sparse145.csv'):
        n=int(r['size'])
        if r['indexed']=='True': assert int(r['visits'])==0
        else: assert int(r['visits'])==n*int(r['ticks'])
        grouped[r['model'],n,r['indexed']].append(float(r['ns_per_tick']))
    rows=[]
    for (m,n,k),a in grouped.items():
        if k!='False':continue
        b=grouped[m,n,'True']
        rows.append(dict(model=m,size=n,scan_ns=round(median(a),2),index_ns=round(median(b),2),speedup=round(median(a)/median(b),3)))
    save('buses',rows)
    edits=defaultdict(list)
    pairs={}
    for r in read(checks/'sections145.csv'):
        k=(r['model'],r['size'],r['tick'])
        if r['local']=='False':pairs[k]=r['hash']
        else: assert r['hash']==pairs[k] and int(r['reused'])>0
        edits[k[0],k[1],r['local']].append(float(r['edit_us']))
    save('edits',[dict(model=m,size=n,local=k,samples=len(a),median_us=round(median(a),3),p95_us=pct(a,95)) for (m,n,k),a in edits.items()])
def openings():
    out=[]
    for name in ['cold-opening','opening','reopen']:
        runs=[read(d/(name+'.csv'))[0] for d in base.glob(prefix+'-Open-*')]
        if not runs:continue
        assert len(runs)==7
        for field in ['first_update_ms','ready_ms','compile_ms','bind_ms','plan_ms','step_published_ms','echo_ms']:
            a=[float(r[field]) for r in runs]
            out.append(dict(stage=name,metric=field,median=median(a),p95=pct(a,95)))
    save('openings',out)
def frames():
    rows=[]
    pauses=[]
    for d in sorted([*base.glob(prefix+'-Window-*'),base/(prefix+'-Long')]):
        if not (d/'player.log').exists() or 'FRAME_TEST_OK' not in (d/'player.log').read_text(errors='replace'):continue
        raw=read(d/'frames.csv')
        pauses.extend(dict(run=d.name,**r) for r in raw if r['phase']=='Unlimited' and float(r['interval_ms'])>100)
        data=[r for r in raw if r['phase']=='Unlimited' and float(r['elapsed_s'])>=10]
        assert all(int(a['tick'])<=int(b['tick']) and int(a['frame'])+1==int(b['frame']) for a,b in zip(data,data[1:]))
        assert all(int(a['published'])<=int(a['tick']) for a in data)
        seconds=float(data[-1]['elapsed_s'])-float(data[0]['elapsed_s'])
        ms=[float(r['interval_ms']) for r in data[1:]]
        assert seconds>=(1799 if d.name.endswith('Long') else 59)
        fps=(int(data[-1]['rendered'])-int(data[0]['rendered']))/seconds
        worst=max(data[1:],key=lambda r:float(r['interval_ms']))
        rows.append(dict(run=d.name,seconds=round(seconds,3),fps=round(fps,3),p95_ms=pct(ms,95),p99_ms=pct(ms,99),
            max_ms=max(ms),over100=sum(t>100 for t in ms),worst_wait=worst['lock_wait_ms'],worst_update=worst['update_ms'],worst_outside=worst['outside_update_ms']))
        print(rows[-1])
    save('frames',rows)
    save('frame-outliers',pauses)
def div():
    reference=base.parent/'V145-Release/FinalDiv'
    output=[]
    for case in ['Div','DivScan']:
        d=base/(prefix+case)
        if not d.is_dir():continue
        assert 'SIM_TEST_OK' in (d/'player.log').read_text(errors='replace')
        assert digest(d/'views.csv')==digest(reference/'views.csv')
        old=read(reference/'cost.csv')
        rows=read(d/'cost.csv')
        assert len(old)==len(rows)==12
        for a,b in zip(old,rows):
            assert all(a[k]==b[k] for k in ['load','ticks','rep','hash']), (d,a,b)
        for load in ['random','max','oneBit','idle']:
            data=[r for r in rows if r['load']==load]
            output.append(dict(case=case,load=load,tps=round(median(int(r['ticks'])*1000/float(r['wall_ms']) for r in data)),
                median_kernel_ms=median(float(r['kernel_ms']) for r in data)))
    save('div',output)
if __name__=='__main__':
    verify()
    openings()
    frames()
    div()
