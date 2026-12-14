"""Verification specific to the mixed scheduler, local edits and v1.3 program images."""
import csv
import sys
from pathlib import Path
from statistics import median

root=Path(__file__).resolve().parent

def rows(path):
    with path.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))

def require(condition,context):
    if not condition:
        raise ValueError(context)

def checks(folder):
    images=rows(folder/'images.csv')
    require([(s['phase'],int(s['instructions_generated']),int(s['graph_builds'])) for s in images] ==
            [('cold',130,1),('warm',0,0),('invalid-op',130,0),('invalid-component',0,1),('options',130,1)],'cache paths')
    require(len({s['hash'] for s in images})==1 and images[1]['restored']=='1','cache state')
    changes=rows(folder/'edits.csv')
    require(len(changes)==12,'edits')
    for a,b in zip(changes[:6],changes[6:]):
        require(a['tick']==b['tick'] and a['hash']==b['hash'] and a['components']==b['components'],(a,b))
        require(a['plan_reused']=='False' and b['plan_reused']=='True','plan reuse')
        require(int(b['relabelled'])==(0 if b['tick'] in ('100','101') else 2),'SCC range')
    mixed=rows(folder/'mixed.csv')
    require(len(mixed)==8,'mixed tests')
    for model in ['SimpleDLS','Snapshot']:
        for cb in ['True','False']:
            case=[r for r in mixed if r['model']==model and r['callback']==cb]
            require({r['burst'] for r in case}=={'True','False'},(model,cb))
            require(len({(r['hash'],r['draws']) for r in case})==1,case)
            for row in case:
                require(int(row['ticks'])==513 and int(row['resumes'])==(512 if cb=='True' else 0) and
                        int(row['calls'])==257+int(row['resumes']),row)
    if (folder/'deadlines.csv').exists():
        deadlines=rows(folder/'deadlines.csv')
        require(len(deadlines)==4 and {(r['model'],r['burst']) for r in deadlines}==
                {(m,b) for m in ('Snapshot','SimpleDLS') for b in ('True','False')} and
                all((r['ticks'],r['callbacks'],r['output'])==('1','1','0') for r in deadlines),
                'callback deadline')
    if (folder/'mixed-alloc.csv').exists():
        alloc=rows(folder/'mixed-alloc.csv')
        require(len(alloc)==2 and all(int(r['allocations'])==0 and int(r['ticks'])==25600 and
                                      int(r['calls'])==100 for r in alloc),alloc)
    print(folder.name,'cache, edits and mixed scheduler OK')

def opening(folder):
    runs=rows(folder/'runs.csv')
    mem=rows(folder/'memory.csv')
    intervals=rows(folder/'intervals.csv')
    require(len(runs)==28 and len(mem)==len(intervals)==14,'opening count')
    for s in runs:
        if s['phase']=='warm':
            require(int(s['generated_ops'])==int(s['graph_builds'])==0 and int(s['graph_hits'])>0,s)
        require(float(s['accepted_ms'])<float(s['ready_ms']) and int(s['sim_chips'])>0,s)
    require(not any(int(s['frames_over_100ms']) for s in intervals), 'frame >100ms')
    print('28 interactive openings. Peak working set MiB', round(max(int(s['peak_working_set_bytes']) for s in mem)/2**20,2),
          'max frame ms',max(float(s['max_ms']) for s in intervals))
    for phase in ('cold','warm'):
        sample=[s for s in runs if s['phase']==phase and s['kind']=='opening']
        print(phase,'ready ms',median(float(s['ready_ms']) for s in sample))

for directory in sys.argv[1:]:
    path=Path(directory)
    if (path/'runs.csv').exists():
        opening(path)
    elif (path/'frame_summary.csv').exists():
        row=next(r for r in rows(path/'frame_summary.csv') if r['phase']=='RealTime20000')
        elapsed=float(row['seconds'])
        if elapsed>=60:
            require(float(row['tps'])*elapsed>=1194000 and float(row['fps'])>=110 and
                    float(row['p95_ms'])<=12 and float(row['p99_ms'])<=20 and int(row['over_100ms'])==0,row)
            print(path.name,'minute target OK')
        else:
            print(path.name,'short test',row['fps'],'FPS',row['tps'],'TPS')
    else:
        checks(path)
