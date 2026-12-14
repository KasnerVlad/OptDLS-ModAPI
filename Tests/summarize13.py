"""Aggregate independent timed runs only after checking per-variant logical results."""
import csv
from collections import defaultdict
from pathlib import Path
from statistics import median
import sys

root=Path(sys.argv[1]) if len(sys.argv)>1 else Path(__file__).parent/'V13-Sparse'

def summarize(file,keys,options,metrics,n):
    with (root/(file+'.csv')).open(newline='') as src:
        rows=list(csv.DictReader(src))
    groups=defaultdict(lambda: defaultdict(list))
    for row in rows:
        groups[tuple(row[k] for k in keys)][row['variant']].append(row)
    if len(groups)!=n:
        raise ValueError('Missing scenarios: '+file)
    with (root/(file+'-summary.csv')).open('w',newline='') as dst:
        out=csv.writer(dst)
        out.writerow(keys+['variant']+['median_'+k for k in metrics])
        for case,variants in groups.items():
            if set(variants)!=set(options):
                raise ValueError((case,variants.keys()))
            if len({r['hash'] for records in variants.values() for r in records})!=1:
                raise ValueError(('Divergence',case))
            for variant,samples in variants.items():
                if sorted(int(s['rep']) for s in samples)!=list(range(7)):
                    raise ValueError(('Repetitions',case,variant))
                out.writerow(list(case)+[variant]+[median(float(s[k]) for s in samples) for k in metrics])
    print(file,len(rows),'samples',len(groups),'matched scenarios')

summarize('variants',['model','fixture','seed','activity'],
          ['single','default','noShare','noMixed','noConflicts','managed'],
          ['wall_us','tps','p95_batch_us','dispatches'],20)
summarize('pack13',['width','activity'],['scalar','packed','events'],['us','ranks','lanes'],10)
summarize('windows',['model','chip'],['default','noShare','noConflicts','noEvents','noNative'],
          ['tps','p95_window_us'],14)
