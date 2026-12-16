from pathlib import Path
from bisect import bisect_left
from analyze import base,prefix,read,save,pct,median
d=base/(prefix+'Probe')
frames={int(r['frame']):r for r in read(d/'frames.csv')}
phases=read(d/'phases.csv')
memory=read(d/'memory.csv')
ticks=[int(s['stamp']) for s in memory]
assert memory and phases
events=[]
for p in phases:
    if float(p['ms'])<=20: continue
    start,stop=int(p['begin']),int(p['end'])
    i=max(0,bisect_left(ticks,start)-1)
    j=min(len(ticks)-1,bisect_left(ticks,stop))
    a,b=memory[i],memory[j]
    area=memory[i:j+1]
    frame=frames.get(int(p['frame'])+1,{})
    events.append(dict(frame=p['frame'],phase=p['phase'],ms=p['ms'],main_cpu_ms=p['cpu_ms'],
        longest_ms=p['longest_ms'],system=p['system'],lock_wait_ms=frame.get('lock_wait_ms'),
        load_max=max(int(r['load']) for r in area),free_min_mib=min(int(r['free_bytes']) for r in area)//1048576,
        faults=int(b['process_faults'])-int(a['process_faults']),
        read_bytes=int(b['process_read_bytes'])-int(a['process_read_bytes']),
        system_reads_s=max(float(r['system_page_reads_s']) for r in area),
        pages_in_s=max(float(r['system_pages_input_s']) for r in area),
        sample_gap_ms=round((ticks[j]-ticks[i])*1000/int(p['frequency']),3)))
save('os-pauses',events)
print('MEMORY',len(memory),'samples', max(int(r['load']) for r in memory),'% peak, page rates',sum(float(r['system_page_reads_s'])>=0 for r in memory))
print('INTERVALS',len(events),'over20,',sum(float(e['ms'])>100 for e in events),'over100')
print(max(events,key=lambda e:float(e['ms']),default=None))
commands=read(d/'latency.csv')
out=[]
for event in ['latched_at','first_published_frame_at']:
    values=[1000*(int(c[event])-int(c['requested_at']))/int(c['frequency']) for c in commands if int(c[event])>0]
    assert values and min(values)>=0
    r=dict(event=event,observed=len(values),sent=len(commands),p50=median(values),p95=pct(values,95),maximum=max(values))
    out.append(r)
    print(r)
save('latency',out)
