"""Classify the longest Unity loop segment for slow frames. No driver attribution."""
from pathlib import Path
from collections import Counter
from statistics import median
import csv,math
here=Path(__file__).resolve().parent
source=here/'PhaseRun'
def read(name):
    with (source/name).open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def write(name,rows):
    if not rows:return
    with (here/name).open('w',encoding='utf8',newline='') as f:
        writer=csv.DictWriter(f,rows[0].keys())
        writer.writeheader()
        writer.writerows(rows)
samples=read('phases.csv')
frames={int(r['frame']):r for r in read('frames.csv')}
outliers=[]
summary=[]
for index,name in enumerate(['Paused','RealTime1000','RealTime20000','Unlimited']):
    rows=[r for r in samples if int(r['phase'])==index and float(frames[int(r['frame'])]['elapsed_s'])>=10]
    assert rows and all(frames[int(r['frame'])]['phase']==name for r in rows)
    assert all(a['end']==b['begin'] for a,b in zip(rows,rows[1:]))
    times=sorted(float(r['ms']) for r in rows)
    def pct(q):return times[math.ceil(q*len(times))-1]
    counter=Counter()
    for r in rows:
        if float(r['ms'])<=20:continue
        item=dict(r)
        item['phase']=name
        a=frames[int(r['frame'])]
        b=frames[int(r['frame'])+1]
        item.update(update_ms=a['update_ms'],wait_ms=a['lock_wait_ms'],outside_ms=b['outside_update_ms'],
           gc_delta=int(b['gc_count'])-int(a['gc_count']),tick_delta=int(b['tick'])-int(a['tick']))
        outliers.append(item)
        counter[r['system']]+=1
    elapsed=sum(times)/1000
    summary.append(dict(phase=name,n=len(times),seconds=round(elapsed,2),fps=round(len(times)/elapsed,2),
        p50_ms=median(times),p95_ms=pct(.95),p99_ms=pct(.99),max_ms=max(times),
        over20=sum(counter.values()),over100=sum(t>100 for t in times),
        most_common=counter.most_common(1)[0][0] if counter else ''))
write('phase-summary.csv',summary)
write('phase-outliers.csv',outliers)
for row in summary:print(row)
