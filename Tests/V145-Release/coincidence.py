"""Align independent UI runs by creation of opening.csv in the ready Update.
This is an approximate recording-clock anchor, not an OS trace or proof of a cause."""
import csv,sys
from datetime import datetime,timezone
from pathlib import Path
here=Path(__file__).resolve().parent
def load(file):
    with file.open(encoding='utf-8-sig',newline='') as f:return list(csv.DictReader(f))
def write(file,data):
    if not data:return
    with (here/file).open('w',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,data[0].keys())
        w.writeheader()
        w.writerows(data)
names=['LongRun2','LongRunRC3']+[f'WindowRC3-{n}' for n in range(1,8)]
anchor=here/'ready-times.csv'
if not anchor.exists():
    if '--record' not in sys.argv or sys.platform!='win32':
        raise RuntimeError('Missing original file creation times')
    data=[]
    for name in names:
        info=(here/name/'opening.csv').stat()
        ns=getattr(info,'st_birthtime_ns',info.st_ctime_ns)
        data.append(dict(run=name,creation_ns=ns))
    write('ready-times.csv',data)
anchors={r['run']:int(r['creation_ns'])*1e-9 for r in load(anchor)}
observed={}
for name in names:
    d=here/name
    if not (d/'latency.csv').exists():
        if '--partial' in sys.argv:continue
        raise RuntimeError(name+' not yet complete')
    ready=int(load(d/'opening.csv')[0]['frames_while_loading'])+1
    with (d/'frames.csv').open(encoding='utf-8-sig',newline='') as f:
        for row in csv.DictReader(f):
            if row['phase']!='Paused':break
            if int(row['frame'])==ready:at=float(row['elapsed_s'])
            end=float(row['elapsed_s'])
    assert 4<=end-at<4.1,(name,end-at)
    observed[name]=anchors[name]+end-at
slow=[]
for r in load(here/'outliers.csv'):
    name=r['run']
    if name not in observed:continue
    t=observed[name]+float(r['elapsed_s'])
    slow.append((name,t-float(r['interval_ms'])*.001,t,r))
summary=[]
for name,start,end,r in slow:
    if float(r['interval_ms'])<=100:continue
    peers=[]
    for other,a,b,s in slow:
        if name==other or min(end,b)-max(start,a)<.020:continue
        peers.append(other+'#'+s['frame']+' ('+s['interval_ms']+' ms)')
    summary.append(dict(run=name,frame=r['frame'],approx_end_utc=datetime.fromtimestamp(end,timezone.utc).isoformat(timespec='milliseconds'),
        interval_ms=r['interval_ms'],outside_ms=r['outside_update_ms'],wait_ms=r['wait_ms'],gc_delta=r['gc_delta'],
        other_over20_overlap=' / '.join(peers)))
write('coincident-pauses.csv',summary)
print('Over 100 ms:',len(summary),'overlapping another process by at least 20 ms:',sum(bool(s['other_over20_overlap']) for s in summary))
