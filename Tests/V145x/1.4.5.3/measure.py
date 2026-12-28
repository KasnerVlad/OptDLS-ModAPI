"""Verify the complete trace before deriving commit, pause and publication statistics."""
from bisect import bisect_right
from math import ceil
from statistics import median
import csv
import sys
from alu import BASE, TESTS, HERE, REF
sys.path.insert(0,str(TESTS/'V14-ALU'))
import verify


def rows(file):
    with file.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))


def measure(tag):
    d=BASE/tag
    case=tag.split('-')[1]
    ref=TESTS/'V14-ALU'/REF[case]
    assert (d/'exit.txt').read_text()=='0' and 'ALU_OK' in (d/'player.log').read_text()
    mode,h,n=(d/'run.txt').read_text().split()
    h=int(h)
    assert n=='64' and (d/'reference.txt').read_text()==ref.name
    expected=(ref/'program.csv').read_bytes()
    if case=='Mid':
        expected=expected.replace(b'\n250,',b'\n200,')
    assert (d/'program.csv').read_bytes()==expected
    program=rows(d/'program.csv')
    assert all(int(row['ticks'])==h for row in program[1:])
    hz=int((d/'device.txt').read_text().split()[0])
    samples=rows(d/'samples.csv')
    assert len(samples)==1296
    for a,b in zip(samples,rows(ref/'samples.csv'),strict=True):
        for key in b:
            if key=='stamp':
                continue
            value=b[key] if key!='tick' else str(500+h*int(b['step']))
            if a[key]!=value:
                raise ValueError((tag,b['step'],program[int(b['step'])]['name'],key,value,a[key]))
    ops=0
    p95=''
    if mode=='mix':
        stores=[row for row in samples if program[int(row['step'])]['mark']=='5'][31:]
        assert [int(v['pc']) for v in stores]==list(range(32,257))
        ops=len(stores)-1
        start,end=stores[0],stores[-1]
        commits=[int(r['stamp']) for r in stores]
        costs=sorted(1000*(b-a)/hz for a,b in zip(commits,commits[1:]))
        p95=costs[ceil(.95*ops)-1]
    else:
        assert mode in ('idle','clock')
        start,end=samples[168],samples[-8]
    lo,hi=int(start['stamp']),int(end['stamp'])
    dt=(hi-lo)/hz
    ticks=int(end['tick'])-int(start['tick'])
    m,=rows(d/'metrics.csv')
    m={k:int(v) for k,v in m.items()}
    assert ticks==6272*h==m['ticks'] and dt>0
    frames=[{k:int(v) for k,v in r.items()} for r in rows(d/'frames.csv') if lo<=int(r['stamp'])<=hi]
    intervals=list(zip(frames,frames[1:]))
    assert intervals and all(a['completed']>=a['published'] and all(a[k]<=b[k] for k in a) for a,b in intervals)
    def gap(f):
        return 100*sum(f(a)==f(b) for a,b in intervals)/len(intervals)
    if mode=='mix':
        # verify.analyze also writes verified.csv. Only use it on a fresh run.
        if not (d/'verified.csv').exists():
            verify.analyze(d)
    lengths=list(map(int,(d/'lengths.csv').read_text().split(',')))
    if m['feedback']:
        assert sum(lengths)==m['calls'] and sum(i*v for i,v in enumerate(lengths))==m['transitions']
    return dict(tag=tag,h=h,ops=ops,tps=ticks/dt,ops_s=ops/dt if ops else '',p95_ms=p95,
                p95_tick_us=m['p95']*1e6/hz if m['p95']>=0 else '',
                fps=(frames[-1]['rendered']-frames[0]['rendered'])*hz/(frames[-1]['stamp']-frames[0]['stamp']),
                intervals=len(intervals),no_commit=gap(lambda a:bisect_right(commits,a['stamp'])) if ops else '',
                no_publish=gap(lambda a:a['publications']),no_tick=gap(lambda a:a['completed']),
                wall=hi-lo,singles=lengths[1],**m)


def save(name,data):
    with (HERE/(name+'.tsv')).open('x',encoding='utf8',newline='') as f:
        w=csv.DictWriter(f,fieldnames=list(data[0]),delimiter='\t',lineterminator='\n')
        w.writeheader()
        for row in data:
            w.writerow({k:round(v,6) if isinstance(v,float) else v for k,v in row.items()})


def startup(tag):
    d=BASE/tag
    row,=rows(d/'start.csv')
    r={k:float(v) for k,v in row.items()}
    root=d/'scratch/Projects/32-bit Computer'
    r['cache']=sum(f.stat().st_size for c in ['LUT','Compiled'] for f in (root/c).rglob('*') if f.is_file())
    r['ready']=sum(r[x] for x in ['compile_ms','bind_ms','plan_ms'])
    return dict(name=tag,**r)


def pairs(tag,a,b,case,count):
    data=[]
    for i in range(1,count+1):
        pair=[]
        for side,build in [('A',a),('B',b)]:
            name=f'{tag}-{case}-{i}-{side}'
            for file,other in [('player.sha256',build),('device.txt',f'{tag}-{case}-1-A')]:
                assert (BASE/name/file).read_bytes()==(BASE/other/file).read_bytes()
            pair.append(measure(name))
        for key in ('calls','transitions','bits','links','executed','bypass'):
            assert pair[0][key]==pair[1][key],(name,key)
        data.append(pair)
    for key in ('ops_s','tps','p95_ms','p95_tick_us','fps','no_commit','no_publish'):
        if data[0][0][key]=='':
            continue
        x,y=zip(*[(v[key],w[key]) for v,w in data])
        if not all(x):
            print(case,key,median(x),median(y))
            continue
        ratios=[v/u for u,v in zip(x,y)]
        print(case,key,*[round(v,5) for v in (median(x),median(y),median(ratios),min(ratios),max(ratios),
              median(ratios[::2]),median(ratios[1::2]),sum(r>1 for r in ratios))])
    return [r for pair in data for r in pair]


if __name__=='__main__':
    if not __debug__:
        raise SystemExit('Assertions required')
    mode,name,*args=sys.argv[1:]
    if mode=='startup':
        tag,*cases=args
        data=[startup(f'{tag}-{case}-{i}-{side}') for i in range(1,4) for case in cases for side in 'AB']
    elif mode in ('pairs','control'):
        a,b,*cases=args
        data=[r for case in cases for r in pairs(name,a,b,case,7 if mode=='pairs' else 3)]
    else:
        data=[measure(tag) for tag in args]
        for r in data:
            print(r)
    if mode!='show':
        save(name,data)
