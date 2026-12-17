"""Apply instrumentation to the isolated test Player only."""
from pathlib import Path
import sys
here=Path(__file__).resolve().parent
sys.path.insert(0,str(here.parent/'V145-Stage1'))
import prepare as stage
stage.base=here
stage.project=here/'scratch/project'
stage.src=stage.project/'Assets/Scripts'
if sys.argv[1]=='trial':
    stage.trial(*sys.argv[2:])
    raise SystemExit
stage.sync()
if sys.argv[1]=='diagnose':
    src='Simulation/FrameProbe.cs'
    stage.patch(src,'Debug.Log("FRAME_TEST_READY");','FramePhases.Install(); PageProbe.Start(); Debug.Log("FRAME_TEST_READY");')
    stage.patch(src,'public static void Record()\n        {','public static void Record()\n        {\n            FramePhases.End();')
    stage.patch(src,'internal static void BeginUpdate() => updateStart=Stopwatch.GetTimestamp();',
                'internal static void BeginUpdate() { updateStart=Stopwatch.GetTimestamp(); FramePhases.Begin(Time.frameCount,phase); }')
    stage.patch(src,'WriteLatency();','WriteLatency(); FramePhases.Save(Folder); PageProbe.Save(Folder);')
    with (stage.src/src).open('a',encoding='utf8') as dest:
        for p in (here.parent/'V145-Release/FramePhases.cs',here/'PageProbe.cs'):
            dest.write('\n'+p.read_text(encoding='utf-8-sig').replace('Window[100000]','Window[300000]'))
    stage.patch('../Editor/SimulationBuild.cs','Builds/Candidate/Sim.exe','Builds/OS/Sim.exe')
elif sys.argv[1]=='bindingbuild':
    src='Simulation/DefinitionCompiler.cs'
    stage.patch(src,'internal static long InstanceBindings, RouteBindings;',"""internal static long InstanceBindings, RouteBindings;
        static readonly Dictionary<Definition,int> counts=new();
        internal static void DumpBindings(string folder,int reopen)
        {
            using var writer=new StreamWriter(Path.Combine(folder,reopen==0?"bindings.tsv":"rebindings.tsv"));
            writer.WriteLine("name\\ttype\\tinstances\\troutes\\tpure\\ttable\\tslots");
            foreach(var pair in counts.OrderByDescending(x=>(x.Key.Routes?.Length??0)*x.Value))
            {
                var def=pair.Key;
                writer.WriteLine($"{def.Source.Name}\\t{def.Source.ChipType}\\t{pair.Value}\\t{pair.Value*(def.Routes?.Length??0)}\\t{def.Pure}\\t{def.Table?.zPolicy}\\t{def.Slots!=null}");
            }
            counts.Clear();
        }""")
    stage.patch(src,'InstanceBindings++;','InstanceBindings++; counts.TryGetValue(def,out int calls); counts[def]=calls+1;')
    stage.patch('Simulation/FrameProbe.cs','bindings=DefinitionCompiler.InstanceBindings;', 'DefinitionCompiler.DumpBindings(Folder,reopen); bindings=DefinitionCompiler.InstanceBindings;')
    stage.patch('../Editor/SimulationBuild.cs','Builds/Candidate/Sim.exe','Builds/Bindings/Sim.exe')
elif sys.argv[1] in ('alubuild','feedbackbuild'):
    from profile_alu import instrument
    instrument(False)
    stage.patch('Simulation/AluProbe.cs','begin=Stopwatch.GetTimestamp();',"""int Direct(SimChip c)
                    {
                        if(c.ImageView) return 1;
                        int total=0;
                        foreach(var child in c.SubChips) total+=Direct(child);
                        return total;
                    }
                    int Slots(SimChip c)
                    {
                        if(c.SlotView) return 1;
                        int total=0;
                        foreach(var child in c.SubChips) total+=Slots(child);
                        return total;
                    }
                    File.WriteAllText(Path.Combine(Folder,"slots.txt"),Slots(root).ToString());
                    File.WriteAllText(Path.Combine(Folder,"images.txt"),Direct(root).ToString());
                    begin=Stopwatch.GetTimestamp();""")
    if sys.argv[1]=='feedbackbuild':
        probe='Simulation/AluProbe.cs'
        stage.patch(probe,'program=new Step[lines.Length-1];','program=new Step[lines.Length-1]; EventPlan.FeedbackProbe.Init(program.Length);')
        stage.patch(probe,'left=s.ticks;','EventPlan.FeedbackProbe.Select(cursor); left=s.ticks;')
        stage.patch(probe,'int n=Simulator.RunBatch','long measured=Stopwatch.GetTimestamp(); int n=Simulator.RunBatch')
        stage.patch(probe,'done+=n; left-=n;', 'EventPlan.FeedbackProbe.Record(cursor,Stopwatch.GetTimestamp()-measured,n==left); done+=n; left-=n;')
        stage.patch(probe,'Debug.Log("ALU_OK");','EventPlan.FeedbackProbe.Save(Folder); Debug.Log("ALU_OK");')
        with (stage.src/probe).open('a',encoding='utf8') as dest:
            dest.write('\n'+(here/'FeedbackProbe.cs').read_text(encoding='utf8'))
    stage.patch('../Editor/SimulationBuild.cs','Builds/v1.4/OptDLS.exe','Builds/ALU/OptDLS.exe')
elif sys.argv[1]!='reset':
    raise ValueError(sys.argv[1])
