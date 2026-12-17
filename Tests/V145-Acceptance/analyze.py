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
    if (base/'RC5-release.sha256').exists():
        prior=(base/'RC5-release.sha256').read_text(encoding='utf-8-sig').splitlines()
        for line in prior:
            h,f=line.split('  ',1)
            assert digest(repo/f)==h.lower(),f
        print('preserved RC5',len(prior))
    if (checks/'lut-slots145.csv').exists():
        if (base/'RC7-release.sha256').exists() and prefix!='RC7':
            prior=(base/'RC7-release.sha256').read_text(encoding='utf-8-sig').splitlines()
            for line in prior:
                h,f=line.split('  ',1)
                assert digest(repo/f)==h.lower(),f
            print('preserved RC7',len(prior))
        slots=read(checks/'lut-slots145.csv')
        ref={int(r['tick']):r for r in slots if r['trial']=='0'}
        assert {(int(r['trial']),int(r['tick'])) for r in slots}=={(i,t) for i in range(4) for t in range(129)}
        assert len(slots)==516
        for r in slots:
            t=int(r['tick'])
            assert ref[t]['hash']==r['hash']
            if t>=81 or r['trial']!='3': assert ref[t]['inner']==r['inner']
            if t<81 and r['trial']!='0':
                assert r['slots']=='True' and (int(r['bindings']),int(r['routes']))==(2,13)
            if t>=81:assert r['slots']=='False'
        rows=read(checks/'drivers145.csv')
        assert len(rows)==4*4*193
        edits=[]
        for n in (0,63,129,4096):
            groups=defaultdict(list)
            for r in rows:
                if int(r['padding'])==n:groups[r['indexed'],r['local']].append(r)
            assert len(groups)==4
            def trace(g):return [(int(a['tick']),a['pcg'],a['hash']) for a in g]
            ref=trace(groups['False','False'])
            assert [t for t,_,_ in ref]==list(range(193))
            for (indexed,local),g in groups.items():
                assert trace(g)==ref
                if local=='False':continue
                assert tuple(int(g[-1][key]) for key in ['adds','updates','removes'])==(36,48,36)
                for kind,delta in [('insert',2),('update',3),('remove',12)]:
                    # One driver change per measurement. Exclude the first cycle.
                    us=[float(r['edit_us']) for r in g if int(r['tick'])>=16 and int(r['tick'])%16==delta]
                    assert len(us)==11
                    edits.append(dict(padding=n,indexed=indexed,change=kind,n=len(us),p50_us=median(us),p95_us=pct(us,95)))
        save('drivers',edits)
        print('driver traces',len(rows),'LUT samples',len(slots))
    if (checks/'rerank145.csv').exists():
        if (base/'RC6-release.sha256').exists():
            prior=(base/'RC6-release.sha256').read_text(encoding='utf-8-sig').splitlines()
            for line in prior:
                h,f=line.split('  ',1)
                assert digest(repo/f)==h.lower(),f
            print('preserved RC6',len(prior))
        routes=read(checks/'rerank145.csv')
        reorders=[]
        for n in (0,63,129,4096):
            selected=[r for r in routes if int(r['padding'])==n]
            full=[r for r in selected if r['local']=='False']
            local=[r for r in selected if r['local']=='True']
            assert len(full)==len(local)==16
            for a,b in zip(full,local):
                assert (a['tick'],a['hash'])==(b['tick'],b['hash'])
                assert int(b['visits'])==int(b['last_ranks'])==4
            assert int(local[-1]['reorders'])==48
            us=[float(r['edit_us']) for r in local[1:]]
            reorders.append(dict(padding=n,count=len(us),median_us=median(us),p95_us=pct(us,95)))
        save('rerank',reorders)
        rows=read(checks/'rerank-conflict145.csv')
        assert len(rows)==4*257
        reference={r['tick']:(r['pcg'],r['hash']) for r in rows if r['indexed']==r['local']=='False'}
        for r in rows:
            assert reference[r['tick']]==(r['pcg'],r['hash'])
            if r['local']=='True' and int(r['tick'])>=3:
                assert int(r['resolvers'])==2 and int(r['reorders'])==1
        rows=read(checks/'feedback145.csv')
        assert len(rows)==20
        for a,b in zip(rows[::2],rows[1::2]):
            assert all(a[k]==b[k] for k in ('size','kind','ticks','hash'))
            assert int(a['steps'])==0 and int(b['steps'])>=int(b['calls'])>0
    for name in ['direct145','feedback145','layout145','sections145','sparse145']:
        assert read(checks/(name+'.csv'))
    if (checks/'graph145.csv').exists():
        timing=defaultdict(dict)
        for r in read(checks/'cost145.csv'):
            timing[int(r['round'])][r['local']]=r
        assert len(timing)==7
        costs=[]
        for trial,group in sorted(timing.items()):
            assert len(group)==2 and group['False']['hash']==group['True']['hash']
            def nanos(mode):
                r=group[mode]
                return int(r['elapsed'])*1e9/int(r['frequency'])/int(r['ticks'])
            costs.append(dict(trial=trial,per_rank_ns=round(nanos('False'),2),per_leaf_ns=round(nanos('True'),2),
                              speedup=round(nanos('False')/nanos('True'),4)))
        save('tree',costs)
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
    if (checks/'graph145.csv').exists():
        rows=read(checks/'graph145.csv')
        summary=[]
        for n in (64,4096,65536):
            group=[r for r in rows if int(r['vertices'])==n]
            assert len(group)==35 and all([int(r[k]) for k in ('visited','changed','private_rows','private_labels')]==[4,2,2,1] for r in group)
            times=[float(r['edit_us']) for r in group if int(r['trial'])>=5]
            summary.append(dict(vertices=n,samples=len(times),median_us=median(times),p95_us=pct(times,95)))
        save('graph',summary)
        mods=read(checks/'extensions145.csv')
        assert len({(r['model'],r['contract'],r['path'],r['opening']) for r in mods})==80
        assert all((int(r['ticks']),int(r['calls']),int(r['fault_calls']),int(r['blocked_retries']))==(276,552,1,2) for r in mods)
        for name,trials,count in [('region145',2,96),('islands145',4,128)]:
            rows=read(checks/(name+'.csv'))
            assert len(rows)==trials*count*(2 if name=='region145' else 1)
            reference={(r['model'],r['tick']):r['hash'] for r in rows if r['trial']=='0'}
            assert all(r['hash']==reference[r['model'],r['tick']] for r in rows)
def openings():
    out=[]
    for name in ['cold-opening','cold-reopen','opening','reopen']:
        runs=[read(d/(name+'.csv'))[0] for d in base.glob(prefix+'-Open-*') if (d/(name+'.csv')).exists()]
        if not runs:continue
        assert len(runs)==7
        fields=['first_update_ms','ready_ms','compile_ms','bind_ms','plan_ms','step_published_ms','echo_ms']
        if 'cache_read_bytes' in runs[0]:
            fields+=['accepted_ms','first_publication_ms','sim_chips','sim_pins','instance_bindings',
                     'route_bindings','cache_read_bytes','managed_bytes','working_set_bytes']
            assert all(float(r['first_publication_ms'])>=float(r['ready_ms']) and int(r['discarded'])==0 for r in runs)
            if name.endswith('reopen'):
                assert all(int(r['reused_graphs'])==1 and int(r['cache_read_bytes'])==0 for r in runs)
            if name=='opening':
                assert all(int(r['cache_read_bytes'])>0 and int(r['binary_hits'])>0 for r in runs)
            if name=='reopen':
                sizes=[]
                for d in base.glob(prefix+'-Open-*'):
                    project=d/'scratch/Projects/32-bit Computer'
                    files=[p for sub in ['Compiled','LUT'] for p in (project/sub).rglob('*') if p.is_file()]
                    sizes.append(sum(p.stat().st_size for p in files))
                assert min(sizes)>0
                out.append(dict(stage=name,metric='cache_bytes',median=median(sizes),p95=pct(sizes,95)))
        for field in fields:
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
    if '--open-only' not in sys.argv:verify()
    openings()
    frames()
    div()
