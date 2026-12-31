"""Compare complete runs and apply the 1.4.5.x thresholds independently."""
from pathlib import Path
from statistics import median
import argparse
import csv
import hashlib
import math

here = Path(__file__).resolve().parent
scratch = here/'scratch'
key = 'model size padding toggle ports edit'.split()
identity = key + 'trial hash metadata pcg draws revision instances wires'.split()
measures = 'save index submit worker commit order bind step view total ordered executed instances wires bytes local checks copies stamps'.split()


def save(name, rows):
    rows = list(rows)
    with (here/(name+'.tsv')).open('w', newline='', encoding='utf8') as f:
        w = csv.DictWriter(f, fieldnames=rows[0], delimiter='\t', lineterminator='\n')
        w.writeheader()
        w.writerows(rows)


def read(tag, build):
    base = scratch/tag
    assert (base/'exit.txt').read_text().strip() == '0'
    assert 'SIM_TEST_OK' in (base/'player.log').read_text(encoding='utf8')
    assert (base/'player.sha256').read_bytes() == (scratch/build/'player.sha256').read_bytes()
    assert (base/'inputs.sha256').read_bytes()==(scratch/'PilotMixed/inputs.sha256').read_bytes()
    with (base/'shared145.csv').open() as f:
        return list(csv.DictReader(f))


def check(left, right, samples, local=True):
    assert len(left) == len(right) == (8 if left[0]['size']=='1024' else 24)*samples
    cells={tuple(row[k] for k in key) for row in left}
    assert len(cells)==len(left)//samples and {c[0] for c in cells}=={'SimpleDLS','Snapshot'}
    for i, (a,b) in enumerate(zip(left,right)):
        for k in identity:
            if a[k]!=b[k]:
                raise ValueError((i,k,a[k],b[k],a,b))
        assert int(a['trial']) == (i//2)%samples and (a['edit']=='True') == bool(i%2)
        if local and a['model']=='Snapshot' and b['local']=='1' and a['edit']=='True':
            assert b['ports']=='False' and int(b['checks'])==4*int(b['size'])
        if local and a['model']=='SimpleDLS' and a['ports']=='False' and a['edit']=='True':
            assert b['local']=='1' and b['ordered']=='0' and a['ordered']!='0'
            assert int(b['checks'])==4*int(b['size'])
    return len(left)


def summaries(tag, rows):
    groups = {}
    for r in rows:
        groups.setdefault(tuple(r[k] for k in key),[]).append(r)
    for cell,group in groups.items():
        n = len(group)
        out = dict(tag=tag,**dict(zip(key,cell)),n=n)
        for name in measures:
            values = sorted(float(r.get(name,0)) for r in group)
            out[name] = median(values)
            if name in ('total','step'):
                out['p95_'+name] = values[math.ceil(n*.95)-1]
                out['actions_s' if name=='total' else 'tps'] = round(n*1e6/sum(values),4)
        out['trace'] = hashlib.sha256(repr([[r[k] for k in identity] for r in group]).encode()).hexdigest()
        yield out


def compare(rows, first):
    cells = {}
    for r in rows:
        cells.setdefault(tuple(r[k] for k in key),[]).append(r)
    for cell, group in cells.items():
        assert len(group)==14
        main = cell == ('SimpleDLS','1','4096','False','False','True')
        for name in ('total','step','tps','actions_s','p95_step','p95_total'):
            a,b = ([float(r[name]) for r in group[i::2]] for i in (0,1))
            ratios = [y/x for x,y in zip(a,b)]
            ratio = median(ratios)
            ab,ba = [median(ratios[i::2]) for i in ((0,1) if first=='AB' else (1,0))]
            delta = median(x-y for x,y in zip(a,b))
            speed = name in ('actions_s','tps')
            wins = sum(r>1 if speed else r<1 for r in ratios)
            ok = True
            if main and name=='total':
                ok = ratio<=.8 and delta>=100 and wins>=5 and max(ab,ba)<1
            if speed: ok=ratio>=.95
            if name.startswith('p95_'): ok=ratio<=1.05
            yield dict(**dict(zip(key,cell)),metric=name,a=median(a),b=median(b),ratio=round(ratio,6),
                       delta=round(delta,4),lo=round(min(ratios),6),hi=round(max(ratios),6),
                       ab=round(ab,6),ba=round(ba,6),wins=wins,passed=ok)


if __name__=='__main__':
    p=argparse.ArgumentParser()
    p.add_argument('series')
    p.add_argument('base')
    p.add_argument('candidate')
    p.add_argument('order',choices=['AB','BA'])
    p.add_argument('samples',type=int)
    args=p.parse_args()
    rows=[]
    for i in range(1,8):
        a,b=[f'{args.series}-{i}-{s}' for s in 'AB']
        x,y=read(a,args.base),read(b,args.candidate)
        check(x,y,args.samples)
        rows.extend(summaries(a,x))
        rows.extend(summaries(b,y))
    save(args.series,rows)
    report=list(compare(rows,args.order))
    save(args.series+'-gates',report)
    for r in report:
        if not r['passed'] or r['metric']=='total' and r['padding']=='4096' and r['edit']=='True':
            print(*(r[k] for k in ('model','padding','toggle','edit','metric','a','b','ratio','passed')))
    if not all(r['passed'] for r in report):
        raise SystemExit('Unconfirmed')
