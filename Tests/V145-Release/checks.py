"""Aggregate the independent regression, activity, reopening and DivF runs."""
import csv,math
from pathlib import Path
from statistics import median
from collections import defaultdict
base=Path(__file__).resolve().parent
def read(p):
    with p.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def write(name,rows):
    with (base/name).open('w',encoding='utf8',newline='') as f:
        out=csv.DictWriter(f,rows[0].keys())
        out.writeheader()
        out.writerows(rows)
def check():
    edits=read(base/'VerifyRC3/bus-edit145.csv')
    assert len(edits)==512
    for offset in (0,256):
        for tick in range(128):
            a,b=edits[offset+tick],edits[offset+tick+128]
            assert a['local']=='False' and b['local']=='True'
            assert all(a[key]==b[key] for key in ('advance','tick','buses','data','received','pcg','hash'))
            assert int(b['edits'])==(tick+1)//4
    for f in ('bus145.csv','transfers145.csv','queue145.csv','leaves145.csv'):
        assert read(base/'VerifyRC3'/f)==read(base/'VerifyRC2'/f),f
    assert read(base/'Verify14RC3/checks14.csv')==read(base/'Verify14RC2/checks14.csv')
    print('RC3: two PCG modes, local and full edits, 512 observations OK')
    rows=read(base/'VerifyRC2/transfers145.csv')
    assert len(rows)==36
    for a,b in zip(rows[::2],rows[1::2]):
        assert all(a[k]==b[k] for k in ('case','size','hash'))
    rows=read(base/'VerifyRC2/bus145.csv')
    assert len(rows)==32
    for a,b in zip(rows[::2],rows[1::2]):
        assert all(a[k]==b[k] for k in ('model','width','source','serial','hash','pcg'))
    print('Transfers and buses match')
def active():
    output=[]
    fields=('model','stimulus','activity','rep','quiet')
    for trial in [1,2]:
        def index(variant):
            rows=read(base/f'Activity{variant}{trial}/activity.csv')
            data={tuple(r[k] for k in fields):r for r in rows}
            assert len(data)==len(rows)
            return data
        before=index('Base')
        after=index('New')
        assert before.keys()==after.keys()
        groups=defaultdict(list)
        for key,a in before.items():
            b=after[key]
            assert a['hash']==b['hash'] and a['ticks']==b['ticks'],(key,a,b)
            if a['quiet']=='True':groups[key[:3]].append((a,b))
        for (model,stimulus,pct),pairs in groups.items():
            def ratio(k):
                return round(median(float(b[k])/float(a[k]) for a,b in pairs if float(a[k])>0),4)
            output.append(dict(trial=trial,model=model,stimulus=stimulus,activity=pct,n=len(pairs),
                base_tps=round(median(float(a['tps']) for a,b in pairs)),
                new_tps=round(median(float(b['tps']) for a,b in pairs)),
                tps_ratio=ratio('tps'),p95_ratio=ratio('p95_us')))
        print('Activity',trial,len(after),'matching rows')
    write('activity-summary.csv',output)
def opening(version=''):
    output=[]
    for prefix in ['cold-','']:
        for kind in ['opening','reopen']:
            rows=[read(base/('Opening'+(version+'-' if version else '')+str(i))/(prefix+kind+'.csv'))[0] for i in range(1,8)]
            result=dict(phase='cold' if prefix else 'warm',kind=kind,n=len(rows))
            for r in rows:
                assert int(r['step_tick'])>0
                r['first_tick_ms']=float(r['ready_ms'])+float(r['step_published_ms'])
            for k in ['first_update_ms','ready_ms','compile_ms','bind_ms','plan_ms','accepted_ms','echo_ms','first_tick_ms']:
                data=sorted(float(r[k]) for r in rows)
                result['p50_'+k]=round(median(data),3)
                result['p95_'+k]=round(data[math.ceil(len(data)*.95)-1],3)
            output.append(result)
    write('opening-summary'+version+'.csv',output)
    print('Opening',len(output)*7,'samples')
def div(version):
    old=read(base.parent/'V14-FinalDiv/cost.csv')
    new=read(base/('FinalDiv'+version)/'cost.csv')
    assert len(old)==len(new) and new
    groups=defaultdict(list)
    for a,b in zip(old,new):
        assert all(a[k]==b[k] for k in ('events','ops','load','rep','ticks','hash')),(a,b)
        groups[b['load']].append(int(b['ticks'])*1000/float(b['wall_ms']))
    write('div-summary'+version+'.csv',[dict(load=k,n=len(v),median_tps=round(median(v))) for k,v in groups.items()])
    print('DivF',len(new),'matching rows')
check()
active()
opening()
opening('RC3')
div('')
div('RC3')
