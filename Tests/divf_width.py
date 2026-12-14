"""Static analysis of the current DivF scalar recipe, format 3, 8 inputs and outputs."""
import csv
import hashlib
import struct
from collections import Counter
from pathlib import Path
from statistics import median

base = Path(__file__).resolve().parent
folder = base/'V14-Fast-Current-Adaptive'
with (folder/'cost.csv').open(encoding='utf-8-sig') as f:
    row = next(csv.DictReader(f))
n = int(row['code']) // int(row['ticks'])
assert row['ops']=='1' and row['groups']=='0'
blob = max((folder/'cache').rglob('*.bin'), key=lambda f:f.stat().st_size).read_bytes()
assert hashlib.sha256(blob[32:]).digest()==blob[:32]
assert struct.unpack_from('<ii',blob,32)==(0x534c444f,3)
ops = list(struct.iter_unpack('<BiiiiI',blob[-32-21*n:-32]))
depth = [0]*(n+11)
levels = Counter()
for i,(kind,a,b,d,shift,mask) in enumerate(ops):
    assert d==i+11 and 0<=a<d and 0<=b<d and kind<=8, (i,ops[i])
    depth[d] = 1+max(depth[a],depth[b])
    levels[depth[d]] += 1
print('count, depth, median width, max width',n,len(levels),median(levels.values()),max(levels.values()))
out = base/'V14-FastChecks'
with (out/'levels.csv').open('w',newline='') as f:
    w=csv.writer(f)
    w.writerow(['level','instructions'])
    w.writerows(sorted(levels.items()))

# Try only adjacent gates as in SelectProgram. A partial vector falls back to scalar.
with (out/'widths.csv').open('w',newline='') as f:
    w=csv.writer(f)
    w.writerow(['lanes','full_groups','instructions_pct'])
    for width in (4,8,16,32,64,128,256,512):
        groups=i=0
        while i+width<=n:
            k,a,b,d,_,_=ops[i]
            if k<=4 and all(op[0]==k and op[1]<d and op[2]<d for op in ops[i+1:i+width]):
                groups+=1
                i+=width
            else:
                i+=1
        values=[width,groups,round(groups*width*100/n,4)]
        w.writerow(values)
        print(values)
