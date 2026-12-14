"""Check each paired Player against the logical reference, report performance by circuit."""
import csv
from pathlib import Path
from statistics import median
import sys

tests=Path(__file__).resolve().parent
out=tests/'V13-Regression'
candidate=sys.argv[1] if len(sys.argv)>1 else 'abi'
ref_prefix=candidate+'-' if (out/f'{candidate}-pre-1').exists() else ''
versions=(ref_prefix+'pre',ref_prefix+'stable',candidate)
if '--ablation' in sys.argv:
    versions=('noShare','noConflicts','noEvents','noNative','noMixed',candidate)
with (out/f'{candidate}-comparison.csv').open('w',newline='') as stream:
    w=csv.writer(stream)
    w.writerow(['stage','chip','baseline','base_tps','candidate_tps','delta_pct','base_p95_us','candidate_p95_us','delta_p95_pct','review'])
    for stage,reference in (('07','Baseline/01.trace'),('07-snapshot','Compiler/01-snapshot.trace')):
        expected=(tests/reference).read_text().splitlines()
        samples={}
        for v in versions:
            for i in range(1,8):
                folder=out/f'{v}-{i}'
                actual=(folder/(stage+'.trace')).read_text().splitlines()
                if expected!=actual:
                    j=next((k for k,(a,b) in enumerate(zip(actual,expected)) if a!=b),min(len(expected),len(actual)))
                    raise ValueError((folder,stage,j,expected[j:j+1],actual[j:j+1]))
                with (folder/(stage+'.csv')).open(newline='') as f:
                    rows=list(csv.DictReader(f))
                assert len(rows)==len({r['chip'] for r in rows})==10
                for r in rows:
                    samples.setdefault((v,r['chip']),[]).append(r)
        for r in rows:
            name=r['chip']
            def value(v,key):
                s=samples[v,name]
                assert len(s)==7
                return median(float(x[key]) for x in s)
            for base in versions[:-1]:
                a,b=value(base,'tps'),value(candidate,'tps')
                p,q=value(base,'p95_us'),value(candidate,'p95_us')
                review=b<a*.95 or q>p*1.05
                w.writerow([stage,name,base,a,b,round(100*(b/a-1),2),p,q,round(100*(q/p-1),2) if p else '',int(review)])
        print(stage, len(versions)*7,'traces matched',len(expected),'rows each')
