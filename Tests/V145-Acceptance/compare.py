from pathlib import Path
import csv, sys
from collections import defaultdict
from statistics import median
from analyze import base,read,save,prefix,pct
def bank():
    def load(folder):
        data=defaultdict(list)
        for r in read(folder/'activity.csv'):
            data[r['model'],r['stimulus'],int(r['activity'])].append(r)
        assert len(data)==20
        return data
    groups=defaultdict(list)
    results=[]
    for trial in range(1,15):
        paths=[base/f'{prefix}-Bank-{mode}-{trial}' for mode in ['baseline','check']]
        if any(not (p/'player.log').exists() or 'SIM_TEST_OK' not in (p/'player.log').read_text(errors='replace') for p in paths):break
        old,new=map(load,paths)
        for k,reference in old.items():
            assert len(reference)==len(new[k])==14
            for a,b in zip(reference,new[k]):
                assert all(a[f]==b[f] for f in ['rep','quiet','ticks','hash']),(trial,k,a,b)
            def measure(dataset,field):
                return median(float(r[field]) for r in dataset[k] if r['quiet']=='True')
            model,source,rate=k
            group=(trial-1)//7+1
            result=dict(model=model,stimulus=source,activity=rate,series=group,pair=trial)
            for field in ['tps','p95_us']:
                a,b=measure(old,field),measure(new,field)
                result['base_'+field]=a
                result['new_'+field]=b
                result[field+'_ratio']=b/a
            results.append(result)
            groups[k,group].append(result)
    save('bank-pairs',results)
    out=[]
    for ((model,source,rate),group),rows in groups.items():
        speed=median(r['tps_ratio'] for r in rows)
        delay=median(r['p95_us_ratio'] for r in rows)
        out.append(dict(model=model,stimulus=source,activity=rate,series=group,n=len(rows),tps_ratio=round(speed,4),
            p95_ratio=round(delay,4),passed=len(rows)==7 and speed>=.95 and delay<=1.05))
    save('bank-summary',out)
    print('Bank',len(results)//20,'pairs',sum(r['passed'] for r in out),'of 40')
    print([r for r in out if r['n']==7 and not r['passed']][:4])
def alu():
    pairs=defaultdict(dict)
    out=[]
    for path in sorted(base.glob(prefix+'-*-*alu-*/samples.csv')):
        folder=path.parent
        if 'ALU_OK' not in (folder/'player.log').read_text(errors='replace'):continue
        _,case,mode,trial=folder.name.split('-')
        ref=base.parent/'V14-ALU'/(folder/'reference.txt').read_text().strip()
        assert (ref/'program.csv').read_bytes()==(folder/'program.csv').read_bytes()
        rows=read(path)
        expected=read(ref/'samples.csv')
        assert len(rows)==len(expected)==1296
        for a,b in zip(rows,expected):
            assert all(a[k]==b[k] for k in b if k!='stamp'),(folder,a,b)
        first,last=rows[168],rows[-8]
        hz=int((folder/'device.txt').read_text().split()[0])
        ticks=int(last['tick'])-int(first['tick'])
        assert ticks==6272*int((folder/'run.txt').read_text().split()[1])
        left,right=int(first['stamp']),int(last['stamp'])
        duration=(right-left)/hz
        frames=[int(r['stamp']) for r in read(folder/'frames.csv') if left<=int(r['stamp'])<=right]
        times=[1000*(b-a)/hz for a,b in zip(frames,frames[1:])]
        row=dict(case=case,mode=mode,trial=trial,tps=round(ticks/duration,2),
            ops=round(224/duration,3) if case!='Held' else '',fps=round(1000*len(times)/sum(times),2),
            p99_ms=round(pct(times,99),3),max_ms=round(max(times),3))
        pairs[case,int(trial)][mode]=row
        out.append(row)
    save('alu',out)
    print('ALU',len(out)*1296,'samples matched')
    summary=[]
    for case in ['Mix','Short','Held']:
        for group in [1,2]:
            matched=[v for (c,t),v in pairs.items() if c==case and (t-1)//7+1==group and len(v)==2]
            if not matched:continue
            ratio=median(r['alu']['tps']/r['oldalu']['tps'] for r in matched)
            row=dict(case=case,series=group,n=len(matched),v14_tps=round(median(r['oldalu']['tps'] for r in matched)),
                new_tps=round(median(r['alu']['tps'] for r in matched)),ratio=round(ratio,4))
            summary.append(row)
            print(row)
    save('alu-summary',summary)
bank()
alu()
