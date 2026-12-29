"""Reuse the 1.4.5.3 ALU driver, its verified tick-mode baseline and trace oracle."""
import sys
from routes import HERE, OLD, BASE, VERSION, directory
sys.path.insert(0,str(OLD.parent))
import alu
import measure

alu.BASE=measure.BASE=BASE
measure.HERE=HERE
local_directory=alu.directory
alu.directory=lambda tag: OLD/'BT' if tag=='Previous' else local_directory(tag)


def fanout_probe():
    driver()
    patch=alu.stage.patch
    name='Simulation/CompiledTransfers.cs'
    patch(name,'int pending=0;', '''int pending=0;
            if(AluMetrics.Active) AluMetrics.fan[0]++;''')
    patch(name,'port=SendRoute(port,routes[port.RouteSlot-1]);','''if(AluMetrics.Active)
                {
                    AluMetrics.fan[1]++;
                    AluMetrics.fan[2]+=routes[port.RouteSlot-1].Length;
                }
                port=SendRoute(port,routes[port.RouteSlot-1]);''')
    patch(name,'var targets=port.ConnectedTargetPins;\n                    uint value=', '''var targets=port.ConnectedTargetPins;
                    if(AluMetrics.Active)
                    {
                        AluMetrics.fan[3]++;
                        AluMetrics.fan[4]+=targets.Length;
                        if(targets.Length>1) AluMetrics.fan[5]++;
                        foreach(var p in targets)
                        {
                            if(p.Through) AluMetrics.fan[6]++;
                            if(p.State==port.State) AluMetrics.fan[7]++;
                            if((p.Consumer>>6)==activeChunk) AluMetrics.fan[8]++;
                        }
                    }
                    uint value=''')
    patch(name,'if(routes==null) { Mark(target,source,false); return; }','''if(AluMetrics.Active)
            {
                AluMetrics.fan[9]++;
                if(routes==null) AluMetrics.fan[10]++;
                if(recurrent.Length!=0) AluMetrics.fan[11]++;
            }
            if(routes==null) { Mark(target,source,false); return; }''')
    patch(name,'Links+=bit.Targets.Length;', '''if(AluMetrics.Active)
                    {
                        AluMetrics.fan[12]++;
                        foreach(var dest in bit.Targets)
                        {
                            AluMetrics.fan[13]++;
                            if(dest.Through && rank<dest.Consumer && dest.Sent) AluMetrics.fan[14]++;
                        }
                    }
                    Links+=bit.Targets.Length;''')
    patch(name,'void NotifySubscriber(int rank)\n        {',
          'void NotifySubscriber(int rank)\n        {\n            if(AluMetrics.Active) AluMetrics.fan[15]++;')
    patch('Simulation/AluProbe.cs','internal static long Quiet,Boundaries;',
          'internal static long Quiet,Boundaries; internal static long[] fan=new long[16];')
    patch('Simulation/AluProbe.cs','AluMetrics.Save(Folder);','''AluMetrics.Save(Folder);
            File.WriteAllLines(Path.Combine(Folder,"fan.csv"),new[]{
                "calls,paths,path_capacity,ports,targets,forks,through,equal,local,wakes,no_routes,recurrent,published,receivers,entries,subscribers",
                string.Join(",",AluMetrics.fan)});''')


driver=alu.add_driver


def compare(tag,build,order,*cases,count=3):
    if order not in ('AB','BA') or not cases:
        raise ValueError(order)
    data=[]
    for i in range(count):
        for case in cases:
            for side in order if i%2==0 else order[::-1]:
                name=f'{tag}-{case}-{i+1}-{side}'
                if case not in ('Short','Mix','Held'):
                    raise ValueError(case)
                if side=='A':
                    alu.VERSION='1.4.5.3'
                    player='Previous'
                else:
                    alu.VERSION=VERSION
                    directory(build)
                    player=build
                alu.trial(name,player,case)
    for case in cases:
        data.extend(measure.pairs(tag,OLD/'BT',build,case,count))
    measure.save(tag,data)
    measure.save(tag+'-start',[measure.startup(r['tag']) for r in data])


if __name__=='__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    action,tag,*args=sys.argv[1:]
    directory(tag)
    if action=='profile':
        alu.VERSION=VERSION
        alu.add_driver=fanout_probe
        alu.build(tag,'ticks')
    elif action=='probe':
        alu.VERSION=VERSION
        alu.trial(tag+'-Short',args[0],'Short')
        measure.save(tag,[measure.measure(tag+'-Short')])
        with (HERE/(tag+'-counts.tsv')).open('x',encoding='utf8',newline='') as out:
            out.write((BASE/(tag+'-Short')/'fan.csv').read_text(encoding='utf-8-sig').replace(',','\t'))
    elif action=='build':
        alu.VERSION=VERSION
        alu.build(tag,'ticks')
    elif action in ('compare','full'):
        compare(tag,*args,count=7 if action=='full' else 3)
    else:
        raise ValueError(action)
