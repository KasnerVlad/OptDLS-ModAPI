"""ALU .3 trace oracle with optional timing of disjoint bus intervals."""
from pathlib import Path
import sys
HERE=Path(__file__).resolve().parent
sys.path.insert(0,str(HERE.parent/'1.4.5.3'))
import alu, measure
alu.BASE=measure.BASE=HERE/'scratch'
alu.VERSION=HERE.name
measure.HERE=HERE
original=alu.add_driver
timing=alu.add_timing
local=alu.directory
previous=HERE.parent/'1.4.5.4/scratch/ST'
alu.directory=lambda tag: previous if tag=='ST' else local(tag)


def add_timing(mode):
    timing(mode)
    name='Simulation/Simulator.cs'
    if 'Plan.HeldBusTick(' not in (alu.stage.src/name).read_text(encoding='utf-8-sig'):
        return
    patch=alu.stage.patch
    patch(name,'InitialPcg = (uint)rng.Next();','stamp=Stopwatch.GetTimestamp(); InitialPcg = (uint)rng.Next();')
    call='Plan.HeldBusTick(InitialPcg, ++simulationFrame);'
    patch(name,call,call+' AluMetrics.Tick(stamp);')
    if mode=='profile':
        patch('Simulation/EventBuses.cs','QuietTicks++;','QuietTicks++; if(AluMetrics.Active) AluMetrics.Quiet++;')
    patch('Simulation/AluProbe.cs','Array.Sort(ticks,0,recorded);',
          'if(recorded!=n) throw new InvalidDataException("missing ticks"); Array.Sort(ticks,0,recorded);')


alu.add_timing=add_timing


def compare(tag,a,b,case,order,count):
    count=int(count)
    assert order in ('AB','BA') and count in (3,7)
    for i in range(count):
        for side in order if i%2==0 else order[::-1]:
            build=a if side=='A' else b
            alu.VERSION='1.4.5.4' if build=='ST' else HERE.name
            name=f'{tag}-{case}-{i+1}-{side}'
            alu.trial(name,build,case)
            measure.measure(name)
    rows=measure.pairs(tag,alu.directory(a),alu.directory(b),case,count)
    measure.save(tag,rows)
    if a=='ST':
        measure.save(tag+'-start',[measure.startup(r['tag']) for r in rows])


def profile():
    original()
    patch=alu.stage.patch
    plan='Simulation/EventPlan.cs'
    probe='Simulation/AluProbe.cs'
    patch(plan,'if(compiledBuses) PrepareBuses();','''if(compiledBuses)
            {
                long begin=System.Diagnostics.Stopwatch.GetTimestamp();
                PrepareBuses();
                if(AluMetrics.Active) {
                    AluMetrics.prepare+=System.Diagnostics.Stopwatch.GetTimestamp()-begin;
                    AluMetrics.prepareCalls++;
                    AluMetrics.active+=activeCount;
                    AluMetrics.random+=randomBuses;
                }
            }''')
    patch('Simulation/EventBuses.cs','if(op.Closing==null) return;', '''if(op.Closing==null) return;
            long closeStart=System.Diagnostics.Stopwatch.GetTimestamp();''')
    patch('Simulation/EventBuses.cs','Links+=b.Drivers.Count;\n            }\n        }','''Links+=b.Drivers.Count;
            }
            if(AluMetrics.Active) {
                AluMetrics.close+=System.Diagnostics.Stopwatch.GetTimestamp()-closeStart;
                AluMetrics.closeCalls++;
            }
        }''')
    patch(probe,'internal static long Quiet,Boundaries;', '''internal static long Quiet,Boundaries,prepare,prepareCalls,active,random,close,closeCalls,skipped,visits,deliveries;
        static int buses;''')
    patch(probe,'bits+=sign*p.BitSteps;', '''bits+=sign*p.BitSteps;
            skipped+=sign*p.SkippedLinks;
            visits+=sign*p.BusVisits;
            deliveries+=sign*p.Deliveries;
            buses=p.BusCount;''')
    patch(probe,'Array.Sort(ticks,0,recorded);','''File.WriteAllLines(Path.Combine(folder,"buses.csv"),new[]{
                "buses,prepare,prepareCalls,active,random,close,closeCalls,skipped,visits,deliveries",
                $"{buses},{prepare},{prepareCalls},{active},{random},{close},{closeCalls},{skipped},{visits},{deliveries}"});
            Array.Sort(ticks,0,recorded);''')
    if 'HeldBusTick(' in (alu.stage.src/'Simulation/EventBuses.cs').read_text():
        patch(probe,'static int buses;', 'static int buses; internal static long held,heldTime;')
        patch(probe,'closeCalls,skipped,visits,deliveries",','closeCalls,skipped,visits,deliveries,held,heldTime",')
        patch(probe,'{visits},{deliveries}"','{visits},{deliveries},{held},{heldTime}"')
        patch('Simulation/EventBuses.cs','decisionSeed=seed;', '''long begin=System.Diagnostics.Stopwatch.GetTimestamp();
            decisionSeed=seed;''')
        patch('Simulation/EventBuses.cs','QuietTicks++;','''if(AluMetrics.Active) {
                AluMetrics.heldTime+=System.Diagnostics.Stopwatch.GetTimestamp()-begin;
                AluMetrics.held++;
            }
            QuietTicks++;''')


if __name__=='__main__':
    if not __debug__:
        raise SystemExit('Assertions required')
    action,tag,*args=sys.argv[1:]
    if action=='profile':
        alu.add_driver=profile
        alu.build(tag,'profile')
    elif action=='build':
        alu.build(tag,*args)
    elif action=='pairs':
        compare(tag,*args)
    elif action=='run':
        build,case,*options=args
        name=tag+'-'+case
        alu.trial(name,build,case,*options)
        row=measure.measure(name)
        file=alu.BASE/name/'buses.csv'
        if file.exists():
            row.update(measure.rows(file)[0])
        measure.save(name,[row])
        print(row)
    else:
        raise ValueError(action)
