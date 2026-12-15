"""Follow-up measurements. The two controls have the same duration in ticks as M250."""
from verify import here,rows,analyze,save,mask
import statistics as st

def control(name):
    folder=here/name
    freq=int((folder/'device.txt').read_text().split()[0])
    data=rows(folder/'samples.csv')
    lo,hi=data[8+8*4*5],data[-8]
    ticks=int(hi['tick'])-int(lo['tick'])
    seconds=(int(hi['stamp'])-int(lo['stamp']))/freq
    assert ticks==6272*int((folder/'run.txt').read_text().split()[1])
    assert int(hi['pc'])==0 and int(lo['pc'])==0
    return dict(test=name,ticks=ticks,seconds=round(seconds,6),tps=round(ticks/seconds,2))
controls=[control(name) for name in ('Held','ClockOnly','Clock250b','Clock250c','Clock16') if (here/name/'device.txt').exists()]
save(here/'controls.csv',controls)
print(controls)
sweep=rows(here/'Sweep/samples.csv')
program=rows(here/'Sweep/program.csv')
mapping=[]
for i,r in enumerate(sweep):
    step=program[int(r['step'])]
    if step['name']!='result': continue
    a,b=int(r['a']),int(r['b'])
    op=int(step['opcode'])
    outcomes={12:a+1,13:a+b,14:a-b,11:a-1,6:a^b,8:a|b,9:a&b,10:~a,7:~(a&b),5:~(a|b),4:~(a^b),2:int(f'{a:032b}'[::-1],2),15:a*b}
    value=outcomes[op]&mask
    assert value==int(r['value'])==int(sweep[i+2]['value'])
    mapping.append(dict(code=op,a=hex(a),b=hex(b),value=hex(value)))
assert len(mapping)==13
save(here/'opcodes.csv',mapping)
print(mapping[:4])
if (here/'Long/device.txt').exists():
    result=analyze(here/'Long')
    save(here/'long_run.csv',[result])
    print(result)
    values=rows(here/'Long/verified.csv')
    assert values[:64]==rows(here/'M250-1/verified.csv')
    data=rows(here/'Long/samples.csv')
    commits=[r for r in data if (int(r['step'])-52)%28==0 and 52+28*32<=int(r['step'])<=52+28*2368]
    assert len(commits)==2337
    freq=int((here/'Long/device.txt').read_text().split()[0])
    w=[]
    for i in range(0,2336,32):
        a,b=commits[i],commits[i+32]
        elapsed=(int(b['stamp'])-int(a['stamp']))/freq
        w.append(dict(end_pc=b['pc'],tps=round(224000/elapsed,2),ops_s=round(32/elapsed,3)))
    save(here/'windows.csv',w)
    print('32-op windows',len(w),min(r['tps'] for r in w),st.median(r['tps'] for r in w),max(r['tps'] for r in w))
