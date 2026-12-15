from clone import *
from pathlib import Path
import sys
scripts=folder/'Assets/Scripts'
def patch(name,*pairs):
    original=bench/'scratch/project/Assets/Scripts'/name
    text=original.read_text(encoding='utf-8-sig')
    for old,new in pairs:
        assert text.count(old)==1,(name,old,text.count(old))
        text=text.replace(old,new)
    (scripts/name).write_text(text,encoding='utf8',newline='\n')

def instrument():
    shutil.copyfile(here/'Markers.cs',scripts/'Simulation/Markers.cs')
    patch('Simulation/AluProbe.cs',
        ('var lines=','Marks.Init(Folder);\n            var lines='),
        ('int n=Simulator.RunBatch','Marks.Batch(cursor,s.ticks,left,s.clock,program.Length);\n                    int n=Simulator.RunBatch'),
        ('done+=n;','Marks.EndBatch();\n                    done+=n;'),
        ('Debug.Log("ALU_OK");','Marks.Save(Folder);\n            Debug.Log("ALU_OK");'))
    patch('Simulation/Simulator.cs',
        ('Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);',
        'Marks.BeginStep(Plan);\n                Step(root, inputs, audio,done>0 && inputs==null && EventPlan.InputEvents);\n                Marks.EndStep(Plan);'))
    patch('Game/Project/Project.cs',
        ('publicationRequested = false;\n\t\t\tSimulator.ApplyModifications();','long publicationStart=Marks.Now();\n            publicationRequested = false;\n\t\t\tSimulator.ApplyModifications();'),
        ('ViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);\n\t\t}\n\n\t\tpublic void StartSimulation()', 'ViewedChip.UpdateStateFromSim(ViewedSimChip, !CanEditViewedChip);\n            Marks.Publication(publicationStart);\n\t\t}\n\n\t\tpublic void StartSimulation()'))
    patch('Simulation/EventPlan.cs',
        ('internal SimChip Chip;', 'internal Marks.Group Stats;\n            internal SimChip Chip;'),
        ('frozen &= noCallbacks;', 'Marks.Split(0);\n            frozen &= noCallbacks;'),
        ('calendar.Wake(Simulator.simulationFrame,current,timerRanks);','Marks.Split(1);\n            calendar.Wake(Simulator.simulationFrame,current,timerRanks);'),
        ('if(compiledBuses) PrepareBuses();','Marks.Split(2);\n            if(compiledBuses) PrepareBuses();\n            Marks.Split(3);'),
        ('Drain(false);','Drain(false);\n            Marks.Split(4);'),
        ('if(op.DeliveryOnly)\n                    {','''bool profile=Marks.Detail && Marks.Inside;
                    long t0=0,oldLinks=0;
                    if(profile){
                        Marks.ActiveGroup=op.Stats;
                        op.Stats.Calls++;
                        oldLinks=Links;
                        t0=Marks.Now();
                    }
                    if(op.DeliveryOnly)
                    {'''),
        ('if(compiledBuses) CloseBuses(op); else Deliver(op);','''if(compiledBuses) CloseBuses(op); else Deliver(op);
                        if(profile){
                            op.Stats.Forward+=Marks.Now()-t0;
                            op.Stats.Deliver++; op.Stats.Wires+=Links-oldLinks;
                        }'''),
        ('if(snapshot && op.Stage) buffer','''if(profile){
                        long nextTime=Marks.Now();
                        op.Stats.Eval+=nextTime-t0;
                        t0=nextTime;
                    }
                    if(snapshot && op.Stage) buffer'''),
        ('else Forward(op,publishing);','''else Forward(op,publishing);
                    if(profile){
                        op.Stats.Forward+=Marks.Now()-t0;
                        op.Stats.Wires+=Links-oldLinks;
                    }'''),
        ('(defer ? next : current).Mark(target);','''if(Marks.Detail && Marks.Inside){
                if(defer)Marks.ActiveGroup.MarkNext++;else Marks.ActiveGroup.MarkNow++;
            }
            (defer ? next : current).Mark(target);'''),
        ('bool changed=!pin.DrivesConflict','if(Marks.Detail && Marks.Inside)op.Stats.Changed++;\n                bool changed=!pin.DrivesConflict'))
    patch('Simulation/LogicBlock.cs',
        ('public void Evaluate()\n        {','public void Evaluate()\n        {\n            bool measured=Marks.Inside && Marks.Detail;\n            long t0=measured ? Marks.Now():0;'),
        ('program.Run(Simulator.Burst,scan);','''long t1=measured?Marks.Now():0;
            program.Run(Simulator.Burst,scan);
            if(measured){
                Marks.ActiveGroup.Kernel+=Marks.Now()-t1;
                Marks.ActiveGroup.Inputs+=t1-t0;
                Marks.ActiveGroup.Ranks+=program.LastRanks;
            }'''))
    with (here/'sources.sha256').open('w') as dst:
        for p in sorted(scripts.rglob('*.cs')):
            print(sha(p),p.relative_to(folder).as_posix(),sep='  ',file=dst)

def trial(src,name,mode):
    for line in (bench/'fixture.sha256').read_text(encoding='utf8').splitlines():
        digest,filename=line.split('  ',1)
        assert sha(bench/'scratch/source'/filename)==digest,filename
    out=here/name
    out.mkdir()
    assert mode in ['off','coarse','fine']
    (out/'mode.txt').write_text(mode)
    (out/'reference.txt').write_text(src)
    for f in ['run.txt','program.csv']:shutil.copyfile(bench/src/f,out/f)
    shutil.copytree(bench/'scratch/source',out/'scratch/Projects/32-bit Computer')
    assert (out/'run.txt').read_text().split()[0] in ['mix','clock','idle']
if __name__=='__main__':
    if len(sys.argv)==1:instrument()
    else:trial(*sys.argv[1:])
