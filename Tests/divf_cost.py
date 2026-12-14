"""Compare fixed traces, rendering and pure-block cost on both DivF revisions."""
import csv
import hashlib
from pathlib import Path
from statistics import median

tests=Path(__file__).resolve().parent
def read(path):
    with path.open(encoding='utf-8-sig',newline='') as f:
        return list(csv.DictReader(f))

def cost():
    out=[]
    for graph in ['Previous','Current']:
        traces={}
        views={}
        for mode in ['Events','Scan','Adaptive']:
            folder=tests/f'V14-Fast-{graph}-{mode}'
            rows=read(folder/'cost.csv')
            assert len(rows)==12
            versions=(folder/'inputs.sha256').read_bytes()
            if mode=='Events': first=versions
            assert versions==first
            for row in read(folder/'views.csv'):
                key=(row['tick'],row['depth'])
                assert views.setdefault(key,row['hash'])==row['hash'],(graph,mode,key)
            for workload in ['random','max','oneBit','idle']:
                cases=[row for row in rows if row['load']==workload]
                assert [row['rep'] for row in cases]==['0','1','2']
                for row in cases:
                    key=(workload,row['rep'])
                    assert traces.setdefault(key,row['hash'])==row['hash'],(graph,mode,key)
                    assert row['ticks']=='128'
                def med(field):
                    return median(float(row[field]) for row in cases)
                def ratio(a,b):
                    return median(100*float(row[a])/float(row[b]) for row in cases) if med(b) else 0
                out.append([graph,mode,workload,int(med('ops')),med('calls')/128,med('ranks')/128,
                            med('code')/128,med('groups')/128,ratio('ranks','code'),ratio('kernel_ms','wall_ms'),
                            med('wall_ms')/128,med('kernel_ms')/128,med('input_ms')/128,med('view_ms')/128,128000/med('wall_ms')])
                print(graph,mode,workload,round(out[-1][-1],1),'TPS',round(out[-1][8],2),'% instructions')
        print(graph,len(traces),'output and RNG hashes,',len(views),'view hashes matched')
    with (tests/'V14-FastChecks'/'cost-summary.csv').open('w',newline='') as f:
        w=csv.writer(f)
        w.writerow('graph,mode,load,plan_ops,calls_tick,ranks_tick,code_tick,groups_tick,processed_pct,kernel_pct,total_ms,kernel_ms,inputs_ms,visible_ms,tps'.split(','))
        w.writerows([[round(v,6) if isinstance(v,float) else v for v in row] for row in out])

def frames(folder):
    rows=read(folder/'frames.csv')
    with (folder/'steady.csv').open('w',newline='') as f:
        w=csv.writer(f)
        w.writerow(['phase','seconds','frames','fps','tps','fps_counter_median','full_replays','full_replay_ms'])
        for name in ['RealTime1000','RealTime20000','Unlimited']:
            phase=[r for r in rows if r['phase']==name]
            data=[r for r in phase if float(r['elapsed_s'])>=2]
            a,b=data[0],data[-1]
            dt=float(b['elapsed_s'])-float(a['elapsed_s'])
            n=int(b['rendered'])-int(a['rendered'])
            assert n==len(data)-1 and dt>5
            ui=median(float(r['display_fps']) for r in data) if 'display_fps' in a else ''
            result=[name,round(dt,4),n,round(n/dt,3),round((int(b['tick'])-int(a['tick']))/dt,3),
                    ui,int(b['restore_calls'])-int(a['restore_calls']),round(float(b['restore_ms'])-float(a['restore_ms']),3)]
            print(folder.name,result)
            w.writerow(result)
    source=folder/'scratch/Projects/32-bit Computer/Chips/32-bit DivF.json'
    if source.exists():
        print('DivF SHA-256',hashlib.sha256(source.read_bytes()).hexdigest())

if __name__=='__main__':
    for name in ['IdleBefore','IdleAfter','DriveAfter','IdleFinal']:
        folder=tests/('V14-'+name)
        if (folder/'frame_summary.csv').exists():frames(folder)
    cost()
