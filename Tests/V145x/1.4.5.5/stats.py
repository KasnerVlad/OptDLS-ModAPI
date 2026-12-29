"""Paired ratios. Timing fields from ALU logs are 10 MHz counter readings."""
from statistics import median
import csv
import sys
from buses import HERE


def compare(rows,keys):
    for key in keys:
        if rows[0][key]=='':
            continue
        a,b=([float(r[key]) for r in rows[k::2]] for k in (0,1))
        if not all(a):
            print(key,median(a),median(b))
            continue
        ratios=[y/x for x,y in zip(a,b,strict=True)]
        print(key,*[round(x,5) for x in (median(a),median(b),median(ratios),median([x-y for x,y in zip(a,b)]),
              min(ratios),max(ratios),median(ratios[::2]),median(ratios[1::2]),sum(x<1 for x in ratios))])


for name in sys.argv[1:]:
    print(name)
    with (HERE/(name+'.tsv')).open(encoding='utf-8-sig') as f:
        data=list(csv.DictReader(f,delimiter='\t'))
    if name=='wake':
        for model in ('SimpleDLS','Snapshot'):
            print(model)
            group=sorted((r for r in data if r['model']==model),key=lambda r:(int(r['pair']),r['mode']))
            compare(group,['hold_ms','wake_ms','p95_wake_us'])
    elif name.endswith('-start'):
        compare(data,['compile_ms','bind_ms','plan_ms','ready','first_tick','managed_bytes','cache'])
    else:
        compare(data,['batch','wall','tps','ops_s','p95_tick_us','p95_ms','first','fps'])
