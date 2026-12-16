"""Validate the release series without running Unity. Uses only the Python standard library."""
import csv,math,sys
from pathlib import Path
from statistics import median
from collections import defaultdict
here=Path(__file__).resolve().parent
part='--partial' in sys.argv
def read(p):
    with p.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))
def write(p,rows):
    if not rows:return
    with (here/p).open('w',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,fieldnames=rows[0].keys())
        w.writeheader()
        w.writerows(rows)
def percentile(data,p):
    return sorted(data)[math.ceil(len(data)*p)-1]
def frun(folder):
    rows=read(folder/'frames.csv')
    warmup=[r for r in rows if r['phase']=='Unlimited' and float(r['elapsed_s'])<10]
    if warmup:
        slowest=max(warmup,key=lambda r:float(r['interval_ms']))
        pre.append(dict(run=folder.name,frame=slowest['frame'],seconds=slowest['elapsed_s'],
          max_ms=slowest['interval_ms'],outside_update_ms=slowest['outside_update_ms'],
          wait_ms=slowest['lock_wait_ms'],over100=sum(float(r['interval_ms'])>100 for r in warmup)))
    rows=[r for r in rows if r['phase']=='Unlimited' and float(r['elapsed_s'])>=10]
    if not rows or len(rows)<2:return
    def delta(k):return float(rows[-1][k])-float(rows[0][k])
    seconds=delta('elapsed_s')
    ms=[float(r['interval_ms']) for r in rows[1:]]
    assert all(int(r['published'])<=int(r['tick']) for r in rows)
    assert all(int(a['frame'])+1==int(b['frame']) and int(a['tick'])<=int(b['tick'])
               and int(a['published'])<=int(b['published']) for a,b in zip(rows,rows[1:])),folder
    for j,r in enumerate(rows[1:]):
        if ms[j]<=20:continue
        pauses.append(dict(run=folder.name,frame=r['frame'],elapsed_s=r['elapsed_s'],interval_ms=ms[j],
          previous_update_tail_ms=round(float(rows[j]['update_ms'])-float(rows[j]['before_drive_ms']),4),
          outside_update_ms=r['outside_update_ms'],
          before_drive_ms=r['before_drive_ms'],wait_ms=r['lock_wait_ms'],restore_ms=r['restore_ms'],
          gc_delta=int(r['gc_count'])-int(rows[j]['gc_count'])))
    frame_results.append(dict(run=folder.name,seconds=round(seconds,3),tps=round(delta('tick')/seconds),
      fps=round(delta('rendered')/seconds,2),p95_ms=percentile(ms,.95),p99_ms=percentile(ms,.99),
      max_ms=max(ms),over20=sum(v>20 for v in ms),over100=sum(v>100 for v in ms),
      gc=round(delta('gc_count')),wait_max=max(float(r['lock_wait_ms']) for r in rows)))
    commands=read(folder/'latency.csv')
    if commands:
        for key in ['latched_at','first_published_frame_at']:
            # The last drive can coincide with the end of the recording.
            assert all(int(r[key])>0 for r in commands[:-1]),(folder,key)
            delays=[(int(r[key])-int(r['requested_at']))*1000/int(r['frequency']) for r in commands if int(r[key])]
            if delays:latency.append(dict(run=folder.name,event=key,observed=len(delays),sent=len(commands),
              p50_ms=round(median(delays),3),p95_ms=round(percentile(delays,.95),3),max_ms=round(max(delays),3)))

frame_results=[];pauses=[];latency=[];pre=[]
for folder in sorted(here.iterdir()):
    if folder.name.startswith(('Window','LongRun','Latency','InputRC3')) and (folder/'latency.csv').is_file():
        frun(folder)
write('windows.csv',frame_results)
write('outliers.csv',pauses)
write('latency.csv',latency)
write('warmup.csv',pre)

alu_root=here/'Retest' if '--rc3' in sys.argv else here
results=[]
for f in sorted(alu_root.glob('*/reference.txt')):
    d=f.parent
    if part and not all((d/n).exists() for n in ('device.txt','samples.csv','frames.csv')):continue
    ref=here.parent/'V14-ALU'/f.read_text().strip()
    assert (ref/'program.csv').read_bytes()==(d/'program.csv').read_bytes()
    rows=read(d/'samples.csv')
    expected=read(ref/'samples.csv')
    assert len(rows)==len(expected)==1296,d
    for a,b in zip(rows,expected):
        assert all(a[k]==b[k] for k in b if k!='stamp'),(d,a,b)
    start,end=rows[168],rows[-8]
    hz=int((d/'device.txt').read_text().split()[0])
    t=int(end['tick'])-int(start['tick'])
    assert t==6272*int((d/'run.txt').read_text().split()[1])
    left,right=int(start['stamp']),int(end['stamp'])
    seconds=(right-left)/hz
    frames=[(int(r['stamp']),int(r['rendered'])) for r in read(d/'frames.csv') if left<=int(r['stamp'])<=right]
    assert all(b[1]==a[1]+1 for a,b in zip(frames,frames[1:]))
    fps=(frames[-1][1]-frames[0][1])*hz/(frames[-1][0]-frames[0][0])
    ms=[1000*(b[0]-a[0])/hz for a,b in zip(frames,frames[1:])]
    workload,variant,trial=d.name.split('-')
    metrics=(read(d/'plan.csv')[0] if variant!='base' else dict(bypassed='',bits='',groups='',lanes=''))
    results.append(dict(workload=workload,variant=variant,trial=int(trial),ticks=t,seconds=round(seconds,6),
      tps=round(t/seconds,2),ops_s=round(224/seconds,3) if workload in ('Mix','Short') else '',
      fps=round(fps,2),p99_ms=round(percentile(ms,.99),3),max_ms=round(max(ms),3),**metrics))
write(alu_root/'alu.csv',results)
stats=[]; split=[]
for key in sorted(set(r['workload'] for r in results)):
    series={k:{r['trial']:r for r in results if r['trial'] and r['workload']==key and r['variant']==k} for k in ('base','new')}
    pairs=sorted(series['base'].keys() & series['new'].keys())
    if not pairs:continue
    for label,subset in [('all',pairs),('A',[i for i in pairs if i<=7]),('B',[i for i in pairs if i>7])]:
        if not subset:continue
        ratio=[series['new'][i]['tps']/series['base'][i]['tps'] for i in subset]
        def values(version,metric):
            return [series[version][i][metric] for i in subset]
        def ops(version):
            return round(median(values(version,'ops_s')),2) if key!='Held' else ''
        (stats if label=='all' else split).append(dict(workload=key,series=label,n=len(subset),
            base_tps=round(median(values('base','tps'))),new_tps=round(median(values('new','tps'))),
            paired_pct=round((median(ratio)-1)*100,2),base_ops_s=ops('base'),new_ops_s=ops('new'),
            new_fps=round(median(values('new','fps')),2),wins=sum(r>1 for r in ratio),
            max_ms=max(values('new','max_ms'))))
write(alu_root/'summary.csv',stats)
write(alu_root/'series.csv',split)
print('ALU runs, matching observations, UI windows:',len(results),len(results)*1296,len(frame_results))
for name in ['07.trace','07-snapshot.trace']:
    data=(here/('AuditRC3' if '--rc3' in sys.argv else 'AuditRC2')/name).read_text().splitlines()
    assert data==(here.parent/'V14-FinalAudit'/name).read_text().splitlines()
    print(name,len(data),'rows match')
if not part:
    windows=[r for r in frame_results if r['run'].startswith('Window')
             and ('RC3' in r['run'])==('--rc3' in sys.argv)]
    assert len(windows)==7 and all(r['seconds']>=59.9 for r in windows)
    soak='LongRunRC3' if '--rc3' in sys.argv else 'LongRun2'
    assert any(r['run']==soak and r['seconds']>1799 for r in frame_results)
    assert len(split)==6 and all(r['n']==7 for r in split)
    assert len(latency)==4 and all(r['observed']>=r['sent']-1 for r in latency),latency
