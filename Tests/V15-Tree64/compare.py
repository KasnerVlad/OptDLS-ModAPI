from pathlib import Path
import csv,sys
from statistics import median
here=Path(__file__).resolve().parent
partial='--partial' in sys.argv
def read(p):
    with p.open(encoding='utf-8-sig',newline='') as f:return list(csv.DictReader(f))
def save(p,rows):
    if rows:
        with (here/p).open('w',encoding='utf-8',newline='') as f:
            w=csv.DictWriter(f,rows[0].keys())
            w.writeheader()
            w.writerows(rows)
pairs=[]
summary=[]
for case,ref in [('Mix','M250-1'),('Short','M16-1')]:
    old=here.parent/'V14-ALU'/ref
    expected=read(old/'samples.csv')
    values=[]
    for i in range(1,8):
        if partial and not all((here/f'{case}-{mode}-{i}'/'device.txt').exists() for mode in ('direct','batch')):continue
        run=dict(workload=case,trial=i)
        for mode in ('direct','batch'):
            d=here/f'{case}-{mode}-{i}'
            assert (d/'program.csv').read_bytes()==(old/'program.csv').read_bytes()
            rows=read(d/'samples.csv')
            assert len(rows)==len(expected)==1296
            for a,b in zip(rows,expected):
                assert all(a[k]==b[k] for k in b if k!='stamp'),(d,a,b)
            a,b=rows[168],rows[-8]
            hz=int((d/'device.txt').read_text().split()[0])
            ticks=int(b['tick'])-int(a['tick'])
            assert ticks==6272*int((d/'run.txt').read_text().split()[1])
            lo,hi=int(a['stamp']),int(b['stamp'])
            frames=[r for r in read(d/'frames.csv') if lo<=int(r['stamp'])<=hi]
            assert all(int(y['rendered'])==int(x['rendered'])+1 for x,y in zip(frames,frames[1:]))
            run[mode+'_tps']=round(ticks*hz/(hi-lo),2)
            run[mode+'_ops_s']=round(224*hz/(hi-lo),2)
            run[mode+'_fps']=round((len(frames)-1)*hz/(int(frames[-1]['stamp'])-int(frames[0]['stamp'])),2)
        run['paired_pct']=round(100*(run['batch_tps']/run['direct_tps']-1),3)
        values.append(run)
        pairs.append(run)
    if not partial:assert len(values)==7
    if values:
        summary.append(dict(workload=case,n=len(values),wins=sum(r['paired_pct']>0 for r in values),
            **{k:round(median(r[k] for r in values),3) for k in values[0] if k not in ('workload','trial')}))
save('comparisons.csv',pairs)
save('summary.csv',summary)
print('Pairs:',len(pairs),'matched observations:',len(pairs)*2*1296)
for r in summary:print(r)
