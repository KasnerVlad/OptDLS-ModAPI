"""Two original series and an independent repeat. Each series contains seven process pairs."""
from collections import defaultdict
import csv
from statistics import median
from pathlib import Path
here=Path(__file__).resolve().parent
def load(p):
    with p.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def output(name,data):
    with (here/name).open('w',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,data[0].keys())
        w.writeheader()
        w.writerows(data)
def read(folder):
    data=defaultdict(list)
    for r in load(folder/'activity.csv'):
        data[r['model'],r['stimulus'],int(r['activity'])].append(r)
    assert len(data)==20
    return data
expected=read(here.parent/'V14-Activity')
rows=[]
groups=defaultdict(list)
for trial in range(1,22):
    base=read(here/f'Bank-V14-{trial}')
    new=read(here/f'Bank-RC2-{trial}')
    for k,ref in expected.items():
        assert len(base[k])==len(new[k])==len(ref)==14
        for a,b,c in zip(base[k],new[k],ref):
            assert all(a[x]==b[x]==c[x] for x in ['rep','quiet','ticks','hash']),(trial,k,a,b,c)
        def med(dataset,key):
            return median(float(a[key]) for a in dataset[k] if a['quiet']=='True')
        model,stimulus,pct=k
        series='ABC'[(trial-1)//7]
        row=dict(model=model,stimulus=stimulus,activity=pct,series=series,trial=trial)
        for key in ['tps','p95_us']:
            a=med(base,key)
            b=med(new,key)
            row['v14_'+key]=a
            row['rc_'+key]=b
            row[key+'_ratio']=round(b/a,5)
        rows.append(row)
        groups[k,series].append(row)
        groups[k,'all'].append(row)
output('bank-pairs.csv',rows)
summary=[]
for ((model,stimulus,pct),series),items in groups.items():
    assert len(items)==(21 if series=='all' else 7)
    def med(k):return median(r[k] for r in items)
    summary.append(dict(model=model,stimulus=stimulus,activity=pct,series=series,
        v14_tps=round(med('v14_tps')),rc_tps=round(med('rc_tps')),tps_ratio=med('tps_ratio'),
        v14_p95_us=med('v14_p95_us'),rc_p95_us=med('rc_p95_us'),p95_ratio=med('p95_us_ratio'),
        pass_both=med('tps_ratio')>=.95 and med('p95_us_ratio')<=1.05))
output('bank-overall.csv',[r for r in summary if r['series']=='all'])
summary=[r for r in summary if r['series']!='all']
output('bank-summary.csv',summary)
print(sum(r['pass_both'] for r in summary),'of',len(summary),'series passed both thresholds')
for r in summary:
    if not r['pass_both']:print(r)
