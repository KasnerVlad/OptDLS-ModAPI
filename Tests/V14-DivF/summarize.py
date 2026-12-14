"""Analyze intervals bounded by the first and last completed workload steps."""
import csv,struct,math,sys
from statistics import median
from collections import Counter
from prepare import root,work,sha,revs
series=sys.argv[1] if len(sys.argv)>1 else 'first'
preset=root/'pairs.bin'
assert sha(preset)==(root/'pairs.sha256').read_text().split()[0]
buf=preset.read_bytes()
pairs=set(struct.iter_unpack('<II',buf))
assert len(pairs)==1048576 and all(b!=0 for a,b in pairs)
def read(f):
    with f.open(newline='',encoding='utf-8-sig') as src:return list(csv.DictReader(src))
def percentile(v,p):return sorted(v)[math.ceil(len(v)*p)-1] if v else None
def save(name,rows):
    with (root/(series+'-'+name+'.csv')).open('w',newline='') as stream:
        wr=csv.DictWriter(stream,fieldnames=rows[0].keys())
        wr.writeheader()
        for row in rows: wr.writerow({k:round(x,5) if type(x)==float else x for k,x in row.items()})
summary=[]
errors=[]
versions={}
for ver in revs:
    folder=root/(series+'-'+ver)
    if not folder.exists():continue
    rows=read(folder/'ticks.csv')
    frames=read(folder/'frames.csv')
    assert all(int(b['rendered'])==int(a['rendered'])+1 for a,b in zip(frames,frames[1:]))
    assert len([r for r in rows if r['phase']=='0'])==6
    peak=max(int(r['working_set_bytes']) for r in read(folder/'memory.csv'))/1048576
    for phase in ('1','2'):
        data=[x for x in rows if x['phase']==phase]
        versions[ver,phase]=data
        assert len(data)>=48 and len(data)%2==0
        start=float(data[0]['start_s'])
        end=float(data[-1]['end_s'])
        dt=end-start
        times=[float(r['time_s']) for r in frames if start<=float(r['time_s'])<=end]
        intervals=[1000*(b-a) for a,b in zip(times,times[1:])]
        bounds=[start]+times+[end]
        gaps=[1000*(b-a) for a,b in zip(bounds,bounds[1:])]
        tick=[1000*(float(r['end_s'])-float(r['start_s'])) for r in data]
        wrong=reset_bad=z=0
        for i,r in enumerate(data):
            ab=(0,0) if i%2 else (0xffffffff,1) if phase=='2' else struct.unpack_from('<II',buf,i*4)
            assert ab==(int(r['a']),int(r['b']))
            q,rem=int(r['quotient']),int(r['remainder'])
            z+=bool(int(r['z']))
            if i%2:
                reset_bad+=bool(q or rem or int(r['z']))
            elif (q,rem)!=divmod(*ab) or int(r['z']):
                wrong+=1
                errors.append(dict(version=ver,phase=phase,pair=i//2+1,a=ab[0],b=ab[1],q=q,r=rem,
                    expected_q=ab[0]//ab[1],expected_r=ab[0]%ab[1],z=r['z']))
        slow=[i+1 for i,t in enumerate(tick) if t>100]
        offset=6+(len(versions[ver,'1']) if phase=='2' else 0)
        summary.append(dict(version=ver,phase=phase,seconds=dt,pairs=len(data)//2,tps=len(data)/dt,ops_s=len(data)/dt/2,
            frames=len(times),fps=len(times)/dt,frame_p95_ms=percentile(intervals,.95),max_gap_ms=max(gaps),
            gaps_gt100=sum(x>100 for x in gaps),tick_p50_ms=median(tick),tick_p95_ms=percentile(tick,.95),
            tick_max_ms=max(tick),ticks_gt100=len(slow),periodic_gt100=sum((i+offset)%100==1 for i in slow),
            divide_p50_ms=median(tick[::2]),reset_p50_ms=median(tick[1::2]),wrong=wrong,reset_nonzero=reset_bad,
            z=z,first_tick_s=float(rows[0]['end_s']),peak_mib=peak))
        print(ver,phase,'pairs',len(data)//2,'TPS %.2f FPS %.2f p95 %.2f gap %.2f max tick %.2f'%(len(data)/dt,len(times)/dt,percentile(intervals,.95) or 0,max(gaps),max(tick)),
              'errors',wrong,'zero',reset_bad,'outputs',Counter(hex(int(x['quotient'])) for x in data[::2]).most_common(3))
save('summary',summary)
if errors:save('errors',errors)
common=[]
baseline='original' if ('original','1') in versions else 'v1.3'
for r in summary:
    phase=r['phase']
    n=min(len(rows) for (v,k),rows in versions.items() if k==phase)
    x=versions[r['version'],phase][:n]
    ref=versions[baseline,phase][:n]
    elapsed=float(x[-1]['end_s'])-float(x[0]['start_s'])
    def value(t):return t['quotient'],t['remainder'],t['z']
    common.append(dict(version=r['version'],phase=phase,pairs=n//2,seconds=elapsed,tps=n/elapsed,
        reference=baseline,mismatches_reference=sum(value(a)!=value(b) for a,b in zip(x[::2],ref[::2])),
        mismatches_math=sum(divmod(int(a['a']),int(a['b']))!=(int(a['quotient']),int(a['remainder'])) for a in x[::2])))
save('common',common)
