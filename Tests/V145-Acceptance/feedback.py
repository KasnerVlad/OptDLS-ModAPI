"""Validate ALU outputs, work and random state, then compare matched 28-step operations."""
from analyze import read,save,base,prefix
from collections import defaultdict
from statistics import median

start=949
end=start+224*28
runs=[]
pairs=[]
blocks=[]
for case in ('Mix','Short','Held'):
    reference=None
    previous=base/f'Before7-{case}-left-1/feedback.csv'
    if prefix!='Before7' and previous.exists():
        reference=[(r['cursor'],r['pcg'],r['executed'],r['links'],r['bits']) for r in read(previous)]
    matched=defaultdict(dict)
    for folder in sorted(base.glob(prefix+'-'+case+'-*-*')):
        if not folder.is_dir() or not (folder/'feedback.csv').exists():continue
        assert 'ALU_OK' in (folder/'player.log').read_text(errors='replace'),folder
        _,_,variant,trial=folder.name.split('-')
        ref=base.parent/'V14-ALU'/(folder/'reference.txt').read_text().strip()
        assert (ref/'program.csv').read_bytes()==(folder/'program.csv').read_bytes()
        assert int((folder/'images.txt').read_text())==2
        samples=read(folder/'samples.csv')
        expected=read(ref/'samples.csv')
        assert len(samples)==len(expected)==1296
        for a,b in zip(samples,expected):
            assert all(a[k]==b[k] for k in b if k!='stamp'),(folder,a,b)
        data=read(folder/'feedback.csv')
        assert len(data)==len(read(ref/'program.csv'))
        assert int(samples[168]['step'])==start-1 and int(samples[-8]['step'])==end-1
        marks=[(r['cursor'],r['pcg'],r['executed'],r['links'],r['bits']) for r in data]
        if reference is None:reference=marks
        assert reference==marks,folder
        active=data[start:end]
        hz=int((folder/'device.txt').read_text().split()[0])
        ticks=int(samples[-8]['tick'])-int(samples[168]['tick'])
        total=lambda key:sum(int(r[key]) for r in active)
        calls=total('calls')
        steps=total('steps')
        work={key:int(active[0][key]) for key in ('ops','compiled','segments','lut','loop_slots','eligible_bits') if key in active[0]}
        if variant=='off':assert not calls and not steps
        if not work['compiled']:
            assert not calls and not steps
        if variant in ('left','right'):
            assert total('mode')==len(active)//2
            assert not any(int(r['calls']) for r in active if r['mode']=='0')
        if work['compiled'] and variant!='off':
            assert steps>=calls>0
        row=dict(case=case,variant=variant,trial=trial,**work,calls=calls,steps=steps,
            steps_per_call=round(steps/calls,3) if calls else 0,bits=total('bits'),executed=total('executed'),
            links=total('links'),lanes=total('lanes'),batch_tps=round(ticks*hz/total('elapsed')),
            wall_tps=round(ticks*hz/(int(samples[-8]['stamp'])-int(samples[168]['stamp']))))
        runs.append(row)
        if variant in ('left','right'):matched[trial][variant]=active
    for trial,group in matched.items():
        if len(group)!=2:continue
        speed=[]
        times=[0,0]
        for index in range(224):
            elapsed={}
            for trace in group.values():
                op=trace[index*28:(index+1)*28]
                mode=int(op[0]['mode'])
                assert all(int(r['mode'])==mode for r in op)
                elapsed[mode]=sum(int(r['elapsed']) for r in op)
                times[mode]+=elapsed[mode]
            ratio=elapsed[0]/elapsed[1]
            speed.append(ratio)
            blocks.append(dict(case=case,trial=trial,operation=index,off=elapsed[0],on=elapsed[1],ratio=round(ratio,6)))
        pairs.append(dict(case=case,trial=trial,faster=sum(s>1 for s in speed),median=round(median(speed),5),
                          combined=round(times[0]/times[1],5)))
    group=[p for p in pairs if p['case']==case]
    if group:
        print(case,'pairs',len(group),'median operation',median(r['median'] for r in group),
              'median total',median(r['combined'] for r in group))
assert runs
save('feedback',runs)
save('feedback-pairs',pairs)
save('feedback-blocks',blocks)
print(len(runs)*1296,'matched samples')
