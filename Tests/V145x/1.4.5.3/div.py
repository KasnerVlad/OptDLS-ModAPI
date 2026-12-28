"""Short DivF guard against the preceding accepted SIM_TEST player."""
from statistics import median
import shutil
import sys
from alu import directory, run, TESTS, UNITY
from measure import rows, save

def build(tag, version, original, mode='ticks'):
    src=TESTS/'V145x'/version/'scratch'/original
    out=directory(tag)
    project=out/'project'
    project.mkdir(parents=True)
    for row in (src/'source.sha256').read_text(encoding='utf8').splitlines():
        _,name=row.split(' ',1)
        dst=project/name
        dst.parent.mkdir(parents=True,exist_ok=True)
        shutil.copyfile(src/'project'/name,dst)
    names=('Assets','Packages','ProjectSettings')
    run.manifest(out/'source.sha256',project,names)
    assert (out/'source.sha256').read_bytes()==(src/'source.sha256').read_bytes()
    file=project/'Assets/Scripts/Simulation/Performance13.cs'
    code=file.read_text(encoding='utf-8-sig')
    if mode=='window':
        start=code.index('            log.WriteLine("events,ops')
        end=code.index('            Simulator.Reset();',start)
        code=code[:start]+'''            log.WriteLine("ops,load,rep,ticks,wall_ms,hash");
            foreach(var pin in root.InputPins) pin.State=0;
            const int ticks=32768;
            for(int rep=-4;rep<31;rep++)
            {
                long start=Stopwatch.GetTimestamp();
                for(int i=0;i<ticks;i++) Simulator.RunSimulationStep(root,null,audio);
                long elapsed=Stopwatch.GetTimestamp()-start;
                plan.RestoreVisible(root);
                ulong hash=Simulator.Pcg;
                foreach(var pin in root.OutputPins) hash=unchecked(hash*1099511628211UL^pin.State);
                if(rep>=0) log.WriteLine($"{plan.Count},idle,{rep},{ticks},{elapsed*1000d/Stopwatch.Frequency:F5},{hash:x16}");
            }
''' + code[end:]
    elif mode!='ticks':
        raise ValueError(mode)
    for before,after in [] if mode=='window' else [
        ('for(int rep=-1;rep<3;rep++)','for(int rep=-2;rep<15;rep++)'),
        ('LogicBlock.CollectCost=true;', 'var times=new long[128];'),
        ('total+=mid-start;', 'times[i]=mid-start; total+=mid-start;'),
        ('LogicBlock.CollectCost=false;', 'Array.Sort(times);'),
        ('groups,lanes,hash"', 'groups,lanes,hash,p95_us"'),
        ('{LogicBlock.Lanes},{hash:x16}', '{LogicBlock.Lanes},{hash:x16},{times[121]*ms*1000:F3}')]:
        assert before in code
        code=code.replace(before,after,1)
    file.write_text(code,encoding='utf8')
    run.manifest(out/'instrumented.sha256',project,names)
    run.launch(out,[UNITY,'-batchmode','-quit','-projectPath',project,'-executeMethod',
                    'SimulationBuild.Versioned','-simVersion',version,'-simCheckBuild'],
               'Exiting batchmode successfully')
    run.manifest(out/'player.sha256',project/'Builds'/('v'+version+'-test'))


def compare(tag, baseline, candidate, start, timing=None):
    if start not in ('AB','BA') or not __debug__:
        raise ValueError('Invalid order or assertions disabled')
    chips=TESTS/'V14-IdleFinal/scratch/Projects/32-bit Computer/Chips'
    preset=TESTS/'V14-DivF/pairs.bin'
    if not chips.is_dir() or not preset.is_file():
        raise FileNotFoundError('Missing DivF fixture')
    builds={'A': TESTS/'V145x/1.4.5.2/scratch'/baseline,'B':directory(candidate)}
    if timing in ('ticks','window'):
        builds['A']=directory(baseline)
    elif timing:
        raise ValueError(timing)
    values=[]
    reference=None
    for i in range(3):
        for side in (start if i%2==0 else start[::-1]):
            build=builds[side]
            player,=(build/'project/Builds').glob('v*-test')
            out=directory(f'{tag}-Div-{i+1}-{side}')
            out.mkdir()
            run.manifest(out/'player.sha256',player)
            assert (out/'player.sha256').read_bytes()==(build/'player.sha256').read_bytes()
            run.launch(out,[player/'OptDLS.exe','-batchmode','-nographics','-simTests',out,
                       '-chips',chips,'-divCost',preset],'SIM_TEST_OK')
            data=rows(out/'cost.csv')
            count,ticks={None:(12,128),'ticks':(60,128),'window':(31,32768)}[timing]
            assert len(data)==count and all(int(r['ticks'])==ticks for r in data)
            assert all(int(r['ops'])==1 for r in data)
            check=[(r['load'],r['rep'],r['ops'],r['hash']) for r in data]
            check.extend((out/name).read_bytes() for name in ('views.csv','inputs.sha256','layout.csv'))
            if reference is None:
                reference=check
            assert check==reference
            values.extend(dict(pair=i+1,side=side,**r) for r in data)
    save(tag,values)
    for load in (('idle',) if timing=='window' else ('random','max','oneBit','idle')):
        def times(i,side):
            return [float(r[key]) for r in values if r['load']==load and r['pair']==i and r['side']==side]
        stats=[('wall_ms',median)]
        if timing=='ticks':
            stats.append(('p95_us',median))
        else:
            stats.append(('wall_ms',lambda x: sorted(x)[int(.95*len(x))]))
        for key,f in stats:
            a,b=[[f(times(i,side)) for i in range(1,4)] for side in 'AB']
            print(load,key,f.__name__,median(a),median(b),median(y/x for x,y in zip(a,b)))

if __name__=='__main__':
    if sys.argv[1]=='build':
        build(*sys.argv[2:])
    else:
        compare(*sys.argv[1:])
