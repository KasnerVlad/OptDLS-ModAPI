"""Summarize the completed single-thread v1.4 trials. Pass --partial while they run."""
import csv
import math
import struct
import sys
from hashlib import sha256
from pathlib import Path
from statistics import median

root=Path(__file__).resolve().parent
partial='--partial' in sys.argv
def folder(name): return root/('V14-'+name)
output=folder('Report')
output.mkdir(exist_ok=True)
def rows(path):
    with path.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def summary(name,data):
    if not data: return
    with (output/(name+'.csv')).open('w',encoding='utf8',newline='') as f:
        writer=csv.DictWriter(f,fieldnames=list(data[0]))
        writer.writeheader()
        writer.writerows(data)
def pct(values,p): return sorted(values)[math.ceil(p*len(values))-1]

def logical():
    base=folder('ReleaseChecks')
    for file in ['07','07-snapshot']:
        ref=root/('Baseline/01.trace' if file=='07' else 'Compiler/01-snapshot.trace')
        assert (base/(file+'.trace')).read_text().splitlines()==ref.read_text().splitlines()
    det=[r for r in rows(base/'time.csv') if r['pace']=='Deterministic']
    assert len(det)==2 and all((r['resume_ticks'],r['remaining'])==('100000','0') for r in det)
    extended=rows(folder('ReleaseWide3')/'checks14.csv')
    for kind in ['flat','nested']:
        for model in ['SimpleDLS','Snapshot']:
            assert {int(r['size']) for r in extended if r['model']==model and r['test']==kind}=={0,1,63,64,65,127,128,129,1025,4097}
    assert len({r['hash'] for r in extended if r['test'].startswith('edit-')})==1
    results=[]
    for case in ['BusRef','BusSerial','BusStudy','InputTrace','FinalTrace','RetestOff','RetestOn','RetestSerial','RetestScalar']:
        if partial and not (folder(case)/'order.csv').exists():continue
        data=rows(folder(case)/'order.csv')
        assert len(data)==2004
        key=[(r['scenario'],r['tick'],r['pcg'],r['draws'],r['hash']) for r in data]
        if case=='BusRef': ref=key
        assert key==ref,case
        for scenario in ['idle','drive']:
            part=[r for r in data if r['scenario']==scenario and int(r['tick'])>10]
            values=[float(r['us']) for r in part]
            results.append(dict(run=case,scenario=scenario,p50_us=median(values),p95_us=pct(values,.95),
                median_links=median(int(r['links']) for r in part),samples=len(part)))
    summary('order',results)
    print('Logic and PCG traces OK')
    variants=[]
    for label,base_name,cases in [
        ('current','BaselineDiv',['BaselineDiv','Scalar','Reorder','Layout','Vector','Widths','FinalDiv']),
        ('previous','Fast-Previous-Adaptive',['PrevScalar','PrevWidth','FinalPrev'])]:
        base=folder(base_name)
        for name in cases:
            trial=folder(name)
            assert (trial/'inputs.sha256').read_bytes()==(base/'inputs.sha256').read_bytes()
            assert rows(trial/'views.csv')==rows(base/'views.csv')
            sample=rows(trial/'cost.csv')
            assert len(sample)==12
            assert [(r['load'],r['rep'],r['hash']) for r in sample]==[(r['load'],r['rep'],r['hash']) for r in rows(base/'cost.csv')],name
            for load in ['random','max','oneBit','idle']:
                runs=[r for r in sample if r['load']==load]
                assert len(runs)==3
                tps=128000/median(float(r['wall_ms']) for r in runs)
                variants.append(dict(graph=label,variant=name,load=load,tps=round(tps,3)))
    summary('cost',variants)
    print('DivF traces OK',[(r['variant'],r['tps']) for r in variants if r['load']=='random'])

def frames():
    data=[]
    for name in ['Trial'+str(i) for i in range(1,8)]+['Drive8','Drive100']:
        if partial and not (folder(name)/'frames.csv').exists(): continue
        records=rows(folder(name)/'frames.csv')
        for phase in (['RealTime20000','Unlimited'] if name=='Drive8' else ['Unlimited']):
            phase_rows=[r for r in records if r['phase']==phase and r.get('display_fps')]
            if partial and (not phase_rows or float(phase_rows[-1]['elapsed_s'])<(60 if phase=='RealTime20000' else 70)):continue
            if phase=='Unlimited':
                j=next(i for i,r in enumerate(phase_rows) if float(r['elapsed_s'])>=10)
                start=phase_rows[j-1]
                measured=phase_rows[j:]
            else:
                start=[r for r in records if r['phase']=='RealTime1000'][-1]
                measured=phase_rows
            stop=measured[-1]
            ticks=int(stop['tick'])-int(start['tick'])
            elapsed=float(stop['elapsed_s'])-(float(start['elapsed_s']) if start['phase']==phase else 0)
            rendered=int(stop['rendered'])-int(start['rendered'])
            assert elapsed>=60 and ticks>0 and rendered==len(measured),(name,phase,elapsed)
            times=[float(r['interval_ms']) for r in measured]
            data.append(dict(run=name,phase=phase,start_tick=start['tick'],end_tick=stop['tick'],ticks=ticks,
                seconds=round(elapsed,6),tps=round(ticks/elapsed,2),fps=round(rendered/elapsed,3),
                p95_ms=pct(times,.95),p99_ms=pct(times,.99),max_ms=max(times),over100=sum(t>100 for t in times),
                input_toggles=sum(int(b['input'])!=(int(a['input']) if a['phase']==phase else 0) for a,b in zip([start]+measured,measured))))
    summary('frames',data)
    trials=[r for r in data if r['run'].startswith('Trial')]
    if trials: print('Idle trials',len(trials),'median TPS',median(r['tps'] for r in trials),'FPS',median(r['fps'] for r in trials))

def graphics():
    samples=[]
    preset=(folder('DivF')/'pairs.bin').read_bytes()
    assert sha256(preset).hexdigest()==(folder('DivF')/'pairs.sha256').read_text().split()[0]
    for version in ['Current','Previous']:
        for mode in ['Pairs','Hold']:
            path=folder('Graphics'+version+mode)
            if partial and not (path/'device.txt').exists(): continue
            ticks=rows(path/'ticks.csv')
            capture=rows(path/'frames.csv')
            if mode=='Pairs' and version=='Previous':
                reference=rows(folder('DivF')/'matched-v1.3/ticks.csv')
                assert len(reference)==len(ticks)
                for i,(a,b) in enumerate(zip(reference,ticks)):
                    assert all(a[k]==b[k] for k in ('phase','a','b','quotient','remainder','z')),i
            for phase in (1,2):
                data=[r for r in ticks if int(r['phase'])==phase]
                assert len(data)==(2000 if mode=='Pairs' else 48)
                wrong=resets=0
                for i,row in enumerate(data):
                    a,b,q,r,z=(int(row[k]) for k in ('a','b','quotient','remainder','z'))
                    assert z==0
                    if i%2 and (phase==1 or mode=='Pairs'):
                        assert a==b==q==r==0
                        resets+=1
                    else:
                        assert (a,b)==(struct.unpack_from('<II',preset,4*i) if phase==1 else (0xffffffff,1))
                        wrong+=int(divmod(a,b)!=(q,r))
                if version=='Current': assert wrong==0,(phase,mode,wrong)
                start=float(data[0]['start_s'])
                end=float(data[-1]['end_s'])
                times=[float(r['time_s']) for r in capture if start<=float(r['time_s'])<=end]
                fps=(len(times)-1)/(times[-1]-times[0]) if len(times)>1 else None
                samples.append(dict(version=version,mode=mode,phase=phase,operations=len(data)-resets,
                    wrong=wrong,tps=round(len(data)/(end-start),3),ops_s=round((len(data)-resets)/(end-start),3),
                    fps=round(fps,3) if fps else ''))
    summary('graphics',samples)
    for row in samples:print(row)

def paired():
    if partial and not (folder('Pair-v14-7')/'07-snapshot.trace').exists():return
    comparison=[]
    for stage in ('07','07-snapshot'):
        samples={}
        for i in range(1,8):
            old,new=(folder(f'Pair-{v}-{i}') for v in ('v12','v14'))
            assert (old/(stage+'.trace')).read_text().splitlines()==(new/(stage+'.trace')).read_text().splitlines()
            for left,right in zip(rows(old/(stage+'.csv')),rows(new/(stage+'.csv')),strict=True):
                chip=left['chip']
                assert chip==right['chip']
                samples.setdefault(chip,[]).append((left,right))
        for name,pairs in samples.items():
            assert len(pairs)==7
            vals=dict(stage=stage,chip=name)
            for field in ('tps','p95_us'):
                a,b=zip(*[(float(x[field]),float(y[field])) for x,y in pairs])
                vals[field+'_v12']=median(a)
                vals[field+'_v14']=median(b)
                vals[field+'_delta_pct']=round(100*(median(y/x for x,y in zip(a,b) if x)-1),2) if any(a) else ''
            comparison.append(vals)
            if name=='FLIP-FLOP':print(vals)
    summary('pairs',comparison)


def final_checks():
    checks=folder('FinalAudit')
    for stage in ('07','07-snapshot'):
        assert (checks/(stage+'.trace')).read_text().splitlines()==(folder('ReleaseChecks')/(stage+'.trace')).read_text().splitlines()
    assert {int(r['drivers']) for r in rows(checks/'conflicts.csv')}=={1,2,3,15,64,65} and len(rows(checks/'conflicts.csv'))==12
    wide=rows(folder('FinalWide')/'checks14.csv')
    assert wide==rows(folder('ProfileWide')/'checks14.csv')
    assert sum(row['test'].startswith('vector-') for row in wide)==32
    assert [row['size'] for row in wide if row['test']=='callbacks']==['202','202']
    for model in ['Snapshot','SimpleDLS']:
        a,b=[row for row in wide if row['model']==model and row['test'].startswith('structural-')]
        assert a['hash']==b['hash'] and int(b['size'])>0
    alloc=rows(folder('ProfileGC')/'allocations.csv')
    assert len(alloc)==141 and int(alloc[0]['allocations'])==3
    assert all(int(row['allocations'])==0 for row in alloc[1:]+rows(folder('ProfileGC')/'mixed-alloc.csv'))
    print('Final traces, tail/structural checks, callbacks and GC.Alloc OK')
    samples=rows(folder('Activity')/'activity.csv')
    assert len(samples)==280
    by_case={}
    for row in samples:
        by_case.setdefault((row['model'],row['stimulus'],row['activity']),[]).append(row)
    result=[]
    for (model,stimulus,activity),group in by_case.items():
        assert len(group)==14 and len({r['hash'] for r in group})==1
        a,b=[[r for r in group if r['quiet']==flag] for flag in ('False','True')]
        assert len(a)==len(b)==7
        assert [r['executed'] for r in a]==[r['executed'] for r in b]
        stats=dict(model=model,stimulus=stimulus,activity=activity)
        for field in ['tps','p95_us']:
            stats[field+'_delta_pct']=round(100*(median(float(y[field])/float(x[field]) for x,y in zip(a,b))-1),2)
        for field in ['quiet_ticks','quiet_spans','longest','wake_us','sleep_us','executed','skipped_ranks']:
            stats[field]=median(float(r[field]) for r in b)
        result.append(stats)
    extra=rows(folder('FurtherActivity')/'activity.csv')
    assert len(extra)==len(samples)
    fields=('model','stimulus','activity','rep','quiet','ticks','executed','hash')
    assert [[r[k] for k in fields] for r in samples]==[[r[k] for k in fields] for r in extra]
    for case in result:
        group=[r for r in extra if all(r[k]==case[k] for k in ('model','stimulus','activity'))]
        a,b=[[r for r in group if r['quiet']==flag] for flag in ('False','True')]
        for field in ['tps','p95_us']:
            case[field+'_repeat_pct']=round(100*(median(float(y[field])/float(x[field]) for x,y in zip(a,b))-1),2)
    summary('activity',result)
    data=rows(folder('Latency')/'latency.csv')
    results=[]
    for key in ['latched_at','first_published_frame_at']:
        lat=[(int(r[key])-int(r['requested_at']))*1000/int(r['frequency']) for r in data if int(r[key])]
        assert len(lat)>0 and min(lat)>=0
        results.append(dict(point=key,commands=len(data),observed=len(lat),p50_ms=median(lat),
                            p95_ms=pct(lat,.95),p99_ms=pct(lat,.99),max_ms=max(lat)))
    summary('latency',results)
    print('Input latency',results)
    series=[r for r in rows(folder('Latency')/'frames.csv') if r['phase']=='Unlimited' and float(r['elapsed_s'])>=10]
    stop=series[-1]
    first=series[0]
    times=[float(r['interval_ms']) for r in series]
    elapsed=float(stop['elapsed_s'])-float(first['elapsed_s'])
    tps=(int(stop['tick'])-int(first['tick']))/elapsed
    print('Buffered trial',round(tps),'TPS',round((len(times)-1)/elapsed,2),'FPS',max(times),'ms max, collections',int(stop['gc_count'])-int(first['gc_count']))
    for a,b in zip(series,series[1:]):
        if float(b['interval_ms'])>=100 or a['gc_count']!=b['gc_count']:
            print('Long frame or GC',b['elapsed_s'],b['interval_ms'],a['gc_count'],b['gc_count'])

if __name__=='__main__':
    logical()
    frames()
    graphics()
    paired()
    if not partial: final_checks()
