"""Recompute the synthetic and ALU profile summaries with Python 3."""
import csv
from statistics import median
from pathlib import Path
from collections import defaultdict
here=Path(__file__).resolve().parent
def read(path):
    with path.open(encoding='utf-8-sig',newline='') as f:return list(csv.DictReader(f))
def save(name,data):
    with (here/name).open('w',encoding='utf-8',newline='') as f:
        w=csv.DictWriter(f,data[0].keys())
        w.writeheader()
        w.writerows(data)
values=defaultdict(dict)
hashes=defaultdict(set)
for r in read(here/'Mix/masks.csv'):
    k,mode,rep=map(int,(r['active'],r['mode'],r['rep']))
    values[k,mode][rep]=1e9*int(r['ticks'])/int(r['frequency'])/int(r['iterations'])
    hashes[k,mode>=4].add(r['hash'])
assert len(values)==17*6 and all(len(v)==12 for v in values.values())
assert all(len(h)==1 for h in hashes.values())
out=[]
for k in sorted(set(k for k,m in values)):
    row={'active':k}
    for mode,name in enumerate(['single','assembled','compiled','over_half','scalar_bits','word_nand']):
        data=values[k,mode]
        row[name+'_ns']=round(median(data.values()),2)
        if mode in (1,2,3,5):
            control=values[k,4 if mode==5 else 0]
            row[name+'_wins']=sum(t<control[i] for i,t in data.items())
    out.append(row)
save('timings.csv',out)
profiles=[]
for name,ref in [('Mix','M250-1'),('Short','M16-1')]:
    d=here/name
    old=here.parent/'V14-ALU'/ref
    assert (d/'program.csv').read_bytes()==(old/'program.csv').read_bytes()
    rows=read(d/'samples.csv')
    expected=read(old/'samples.csv')
    assert len(rows)==len(expected)==1296
    for a,b in zip(rows,expected):
        assert all(a[k]==b[k] for k in b if k!='stamp'),(name,a,b)
    leaves=read(d/'occupancy.csv')
    work=read(d/'work.csv')[0]
    def visits(test):
        return sum(int(r['visits']) for r in leaves if test(int(r['ready_at_entry']),int(r['capacity'])))
    n=visits(lambda k,c:True)
    row=dict(name=name,ticks=int(rows[-8]['tick'])-int(rows[168]['tick']),visits=n,**work,
        mean_ready=round(sum(int(r['visits'])*int(r['ready_at_entry']) for r in leaves)/n,4),
        mean_steps=round(int(work['steps'])/n,4),at_least_8=visits(lambda k,c:k>=8),
        over_half=visits(lambda k,c:2*k>c),full=visits(lambda k,c:k==c),
        full64=visits(lambda k,c:k==64),max_ready=max(int(r['ready_at_entry']) for r in leaves))
    for q,label in enumerate(['local','other','next']):
        r=read(d/'requests.csv')[q]
        counts={int(x['distinct_targets']):int(x['count']) for x in read(d/'batches.csv') if int(x['queue'])==q}
        assert sum(k*v for k,v in counts.items())==int(r['unique_in_batch'])
        row[label+'_requests']=int(r['requests'])
        row[label+'_unique']=int(r['unique_in_batch'])
        row[label+'_masks']=sum(counts.values())
        row[label+'_multi']=sum(v for k,v in counts.items() if k>1)
        row[label+'_max']=max(counts,default=0)
    profiles.append(row)
save('profiles.csv',profiles)
print('Checked both ALU traces and all benchmark hashes')
