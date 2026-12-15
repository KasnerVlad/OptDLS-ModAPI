"""Summarise timings without treating nested markers as independent samples."""
from pathlib import Path
import csv,statistics,sys,math
from collections import defaultdict
root=Path(__file__).resolve().parent
old=root.parent/'V14-ALU'
def read(file):
    with file.open(encoding='utf-8-sig') as stream:return list(csv.DictReader(stream))
def write(name,data):
    if data:
        with (root/name).open('w',newline='',encoding='utf8') as f:
            w=csv.DictWriter(f,fieldnames=list(data[0]))
            w.writeheader()
            w.writerows(data)
def pct(a,b):return round(100*a/b,3) if b else 0
def combine(data,key):
    out=defaultdict(lambda:defaultdict(int))
    for row in data:
        for field,val in row.items():
            if field not in ['owner','owner_id','definition','kind','clock','offset']:
                out[row[key] if key else 'all'][field]+=int(val)
    return out
def run(path):
    ref=old/(path/'reference.txt').read_text().strip()
    assert (ref/'program.csv').read_bytes()==(path/'program.csv').read_bytes()
    actual=read(path/'samples.csv')
    expected=read(ref/'samples.csv')
    assert len(actual)==len(expected)==1296
    for a,b in zip(actual,expected):
        assert all(a[k]==b[k] for k in b if k!='stamp'),(path,a,b)
    first,last=actual[8+8*4*5],actual[-8]
    assert (int(first['step']),int(last['step']))==(948,7220)
    t=read(path/'timing.csv')[0]
    scale=int(t['frequency'])
    assert scale==int((path/'device.txt').read_text().split()[0])
    ticks=int(last['tick'])-int(first['tick'])
    assert ticks==6272*int((path/'run.txt').read_text().split()[1])
    wall=(int(last['stamp'])-int(first['stamp']))/scale
    frames=[(int(r['stamp']),int(r['rendered'])) for r in read(path/'frames.csv') if int(first['stamp'])<=int(r['stamp'])<=int(last['stamp'])]
    fps=(frames[-1][1]-frames[0][1])*scale/(frames[-1][0]-frames[0][0])
    intervals=sorted(1000*(b[0]-a[0])/scale for a,b in zip(frames,frames[1:]))
    assert all(b[1]==a[1]+1 for a,b in zip(frames,frames[1:]))
    totals=dict(test=path.name,ref=ref.name,ticks=ticks,seconds=round(wall,6),tps=round(ticks/wall,2),fps=round(fps,2),
                ops_s=round(224/wall,3) if ref.name.startswith("M") else '',
                frame_p99_ms=round(intervals[math.ceil(.99*len(intervals))-1],4),frame_max_ms=round(intervals[-1],4),
                trace_rows=len(actual),overhead_pct='',timer_ns=round(int(t['paired_timer_total'])/int(t['calibration_count'])/scale*1e9,2))
    scores.append(totals)
    mode=(path/'mode.txt').read_text().strip()
    assert mode==path.name.split('-')[-1]
    if mode=='off':return
    phases=read(path/'markers.csv')
    agg=combine(phases,None)['all']
    assert agg['ticks']==ticks,(path,agg,ticks)
    total=agg['total']
    assert sum(agg[k] for k in ('init','inputs','calendar','buses','drain','other'))==total
    for label,data in [(None,{'all':agg}),('offset',combine(phases,'offset')),('clock',combine(phases,'clock'))]:
        for key,r in data.items():
            if not r['ticks']:continue
            phase_rows.append(dict(test=path.name,section=label or 'total',part=key,ticks=r['ticks'],
               ms=round(r['total']*1000/scale,4),time_pct=pct(r['total'],total),ops=r['executed'],ops_pct=pct(r['executed'],agg['executed']),
               links=r['links'],links_pct=pct(r['links'],agg['links']),quiet=r['quiet'],skipped=r['skipped'],full=r['full'],partial=r['partial']))
    s=dict(test=path.name,sim_steps_ms=round(total*1000/scale,3),step_pct_of_wall=pct(total,wall*scale),
        batch_pct_of_wall=pct(int(t['batch_time']),wall*scale),publish_ms=round(int(t['publish_time'])*1000/scale,4),
        publications=t['publications'],gc=t['gc'])
    for k in ('init','inputs','calendar','buses','drain','other'):s[k+'_pct']=pct(agg[k],total)
    stages.append(s)
    if mode!='fine':return
    events=read(path/'events.csv')
    sums=combine(events,None)['all']
    assert sums['calls']==agg['executed']+sums['delivery_only']
    assert sums['links']==agg['links']
    for label in ('owner','kind','definition'):
        result=combine(events,label)
        for name,r in sorted(result.items(),key=lambda pair:-pair[1]['calls']):
            groups.append(dict(test=path.name,by=label,name=name,calls=r['calls'],calls_pct=pct(r['calls'],sums['calls']),
              links=r['links'],links_pct=pct(r['links'],sums['links']),now=r['immediate_marks'],deferred=r['deferred_marks'],
              eval_pct_drain=pct(r['evaluate'],agg['drain']),forward_pct_drain=pct(r['forward'],agg['drain']),
              native_kernel_pct_drain=pct(r['native_kernel'],agg['drain']),changed=r['changed_outputs']))
    detail.append(dict(test=path.name,eval_pct=pct(sums['evaluate'],agg['drain']),forward_pct=pct(sums['forward'],agg['drain']),
        residual_pct=pct(agg['drain']-sums['evaluate']-sums['forward'],agg['drain']),native_kernel_pct=pct(sums['native_kernel'],agg['drain']),
        native_inputs_pct=pct(sums['native_inputs'],agg['drain']),**{k:sums[k] for k in ['calls','delivery_only','immediate_marks','deferred_marks','native_ranks']}))
scores=[];phase_rows=[];stages=[];groups=[];detail=[]
for path in sorted(root.iterdir()):
    if (path/'timing.csv').is_file():run(path)
if '--partial' not in sys.argv:
    order=read(root/'order.csv')
    assert len(order)==len(scores)==25
    assert {(r['test'],r['ref']) for r in scores}=={(r['test'],r['ref']) for r in order}
    for ref in {r['ref'] for r in scores}:
        for field in ('ops','links','ticks'):
            names={r['test'] for r in scores if r['ref']==ref}
            assert len({p[field] for p in phase_rows if p['part']=='all' and p['test'] in names})==1
for r in scores:
    ref=next((x for x in scores if x['test']==r['test'].split('-')[0]+'-off'),None)
    if ref:r['overhead_pct']=round(100*(r['seconds']/ref['seconds']-1),2)
series=[]
for ref in sorted({r['ref'] for r in scores}):
    for mode in ('off','coarse','fine'):
        rows=[r for r in scores if r['ref']==ref and r['test'].endswith('-'+mode)]
        if not rows:continue
        names={r['test'] for r in rows}
        def median(data,k):
            values=[r[k] for r in data if r['test'] in names and r[k]!='']
            return statistics.median(values) if values else ''
        def part(name):return [p for p in phase_rows if p['part']==name]
        if mode!='off':
            for k in ('links','ops','ticks'):
                assert len({p[k] for p in part('all') if p['test'] in names})==1
        series.append(dict(ref=ref,mode=mode,n=len(rows),tps_min=min(r['tps'] for r in rows),
            tps_med=median(rows,'tps'),tps_max=max(r['tps'] for r in rows),fps_med=median(rows,'fps'),
            frame_max_ms=max(r['frame_max_ms'] for r in rows),ops_s_med=median(rows,'ops_s'),
            first_time_pct=median(part('first'),'time_pct'),first_links_pct=median(part('first'),'links_pct'),
            drain_pct=median(stages,'drain_pct'),step_pct=median(stages,'step_pct_of_wall')))
for n,data in [('runs',scores),('summary',series),('offsets',phase_rows),('stages',stages),('groups',groups),('detail',detail)]:write(n+'.csv',data)
print('Traces matched:',len(scores),sum(s['trace_rows'] for s in scores),'rows')
