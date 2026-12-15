"""Validate every marked cycle independently. Wall clock timings exclude setup and readback."""
from pathlib import Path
import statistics as st
import csv, sys, math
here=Path(__file__).resolve().parent
mask=0xffffffff
def rows(path):
    with path.open(encoding='utf-8-sig') as f:return list(csv.DictReader(f))
def save(path,items):
    if not items:return
    with path.open('w',newline='',encoding='utf8') as f:
        w=csv.DictWriter(f,fieldnames=list(items[0]))
        w.writeheader()
        w.writerows(items)
def percentile(seq,p):
    return sorted(seq)[math.ceil(len(seq)*p)-1]
def analyze(directory):
    mode,h,n=(directory/'run.txt').read_text().split()
    h,n=int(h),int(n)
    freq=int((directory/'device.txt').read_text().split()[0])
    program=rows(directory/'program.csv')
    data=[{k:int(v) for k,v in r.items()} for r in rows(directory/'samples.csv')]
    assert [r['step'] for r in data]==[i for i,s in enumerate(program) if int(s['mark'])]
    samples={r['step']:r for r in data}
    ticks=0
    for i,item in enumerate(program):
        ticks+=int(item['ticks'])
        if i in samples: assert samples[i]['tick']==ticks
    result=[]
    reg={1:0,2:1,3:7,4:0x811c9dc5,5:0x01000193,6:0,8:0}
    base=52
    pc=0
    def match(row,**checks):
        for field,expected in checks.items():
            assert row[field]==expected,(directory.name,row['tick'],field,hex(row[field]),hex(expected))
    for i in range(n):
        dest=1+(i+2)%3
        ops=[(1+i%3,1+(i+1)%3,dest,13)]
        if mode=='mix':ops.extend([(8,dest,8,13),(4,dest,6,6),(6,5,4,15)])
        for lhs,rhs,out,op in ops:
            pc+=1
            x,y=reg[lhs],reg[rhs]
            v={13:x+y,6:x^y,15:x*y}[op]&mask
            pos=base+(pc-1)*28
            a,b,alu,r,c=[samples[pos+j] for j in (8,16,20,26,28)]
            assert int(program[pos+20]['opcode'])==op
            match(a,regAddr=lhs,value=x,reg=x,z=0,a=x)
            match(b,regAddr=rhs,value=y,reg=y,z=0,a=x,b=y)
            match(alu,success=1,raw=v,result=v,resultZ=0)
            match(r,value=v,result=v,regAddr=out,regData=v,z=0)
            match(c,pc=pc,result=v,regAddr=out,regData=v)
            reg[out]=v
        result.append(dict(index=i+2,fibonacci=reg[dest],accumulator=reg[8],hash32=reg[4],pc=pc,flags=c['flags']))
    for r,addr in zip(data[-7:],reg,strict=True):match(r,regAddr=addr,value=reg[addr],reg=reg[addr],z=0,pc=pc)
    assert result[-1]['fibonacci']==reg[dest]
    save(directory/'verified.csv',result)
    # Drop 8 complete Fibonacci iterations (32 ALU operations for the mixed case).
    scale=len(ops)
    ks=8*scale
    commits=[samples[base+28*i] for i in range(ks,pc+1)]
    start,end=commits[0],commits[-1]
    wall=(end['stamp']-start['stamp'])/freq
    steps=end['tick']-start['tick']
    assert steps==28*h*(pc-ks)
    frame=[(int(r['stamp']),int(r['rendered'])) for r in rows(directory/'frames.csv') if start['stamp']<=int(r['stamp'])<=end['stamp']]
    assert len(frame)>2
    dt=[1000*(b[0]-a[0])/freq for a,b in zip(frame,frame[1:])]
    fps=(frame[-1][1]-frame[0][1])*freq/(frame[-1][0]-frame[0][0])
    costs=[1000*(b['stamp']-a['stamp'])/freq for a,b in zip(commits,commits[1:])]
    ops_per_sec=(pc-ks)/wall
    return dict(trial=directory.name,workload=mode,half_ticks=h,verified=pc,measured=pc-ks,ticks=steps,seconds=round(wall,6),tps=round(steps/wall,2),
        clocks_s=round(steps/wall/(2*h),3),ops_s=round(ops_per_sec,3),fib_s=round(ops_per_sec/scale,3),op_p95_ms=round(percentile(costs,.95),3),
        fps=round(fps,3),frame_p95_ms=round(percentile(dt,.95),3),frame_max_ms=round(max(dt),3),over100=sum(t>100 for t in dt),
        flag_changes=sum(a['flags']!=b['flags'] for a,b in zip(commits,commits[1:])),final_fib=reg[dest],sum32=reg[8],hash32=reg[4])
if __name__=='__main__':
    if len(sys.argv)>1:
        for name in sys.argv[1:]:
            print(analyze(here/name))
    else:
        out=[]
        for label in ['M4','M16','M250','F250']:
            for i in range(1,4):out.append(analyze(here/f'{label}-{i}'))
        save(here/'trials.csv',out)
        summary=[]
        for label in ['M4','M16','M250','F250']:
            group=[r for r in out if r['trial'].startswith(label+'-')]
            summary.append(dict(group=label,**{k:st.median(r[k] for r in group) for k in ('tps','clocks_s','ops_s','fib_s','fps','frame_p95_ms','op_p95_ms')},
                min_tps=min(r['tps'] for r in group),max_tps=max(r['tps'] for r in group),
                max_frame=max(r['frame_max_ms'] for r in group),over100=sum(r['over100'] for r in group)))
        save(here/'summary.csv',summary)
        print('Validated operations',sum(r['verified'] for r in out))
        print((here/'summary.csv').read_text())
