using System;
using System.Diagnostics;
using System.IO;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static (ChipDescription,ChipLibrary) RouteFixture(int depth,int branches)
        {
            var c=new Circuit();
            var x=c.Input();
            var en=c.Input();
            c.Output(c.Gate("D-LATCH",x,en));
            c.Output(c.Gate("NAND",x,x));
            var desc=c.Description("route core");
            var lib=library.Snapshot(desc);
            lib.CacheDirectory=null;
            for(int level=1;level<=depth;level++)
            {
                int n=level==depth ? branches : 1;
                c=new Circuit();
                x=c.Input();
                en=c.Input();
                var children=new SubChipDescription[n];
                for(int j=0;j<n;j++)
                {
                    int id=901+j;
                    children[j]=new SubChipDescription { ID=id,Name=desc.Name };
                    c.Wire(x,new PinAddress(id,desc.InputPins[0].ID));
                    c.Wire(en,new PinAddress(id,desc.InputPins[1].ID));
                    foreach(var pin in desc.OutputPins) c.Output(new PinAddress(id,pin.ID));
                }
                desc=c.Description("route layer "+level);
                desc.SubChips=children;
                lib.NotifyChipSaved(desc);
            }
            return (desc,lib);
        }

        static void MeasureRoutes()
        {
            const int repeats=8192, depth=8, branches=32;
            var (desc,lib)=RouteFixture(depth,branches);
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Reset(41);
            var audio=new SimAudio();
            long start=Stopwatch.GetTimestamp();
            var root=Simulator.BuildSimChip(desc,lib);
            Simulator.Prepare(root);
            long built=Stopwatch.GetTimestamp();
            root.InputPins[1].State=1;
            root.InputPins[0].State=0;
            Simulator.RunSimulationStep(root,null,audio);
            long first=Stopwatch.GetTimestamp();
            var p=Simulator.Plan;
            using var file=new StreamWriter(folder+"/routes.csv");
            file.WriteLine("timed,hz,ticks,elapsed,p95,repeat95,build,first,links,bypass,forks,executed,feedback,hash,pcg,managed");
            var ticks=new long[repeats*12];
            var spans=new long[repeats];
            foreach(bool timed in new[]{false,true})
            {
                Run(256,false);
                long links=p.Links,bypass=p.Bypassed,forks=p.BranchCopies,executed=p.Executed,feedback=p.TransitionSteps;
                // profile begin
                long begin=Stopwatch.GetTimestamp();
                Run(repeats,timed);
                long elapsed=Stopwatch.GetTimestamp()-begin;
                // profile end
                if(timed) { Array.Sort(ticks); Array.Sort(spans); }
                long P95(long[] a) => a[(a.Length*95+99)/100-1];
                file.WriteLine($"{timed},{Stopwatch.Frequency},{ticks.Length},{elapsed},{P95(ticks)},{P95(spans)},{built-start},{first-built},{p.Links-links},{p.Bypassed-bypass},{p.BranchCopies-forks},{p.Executed-executed},{p.TransitionSteps-feedback},{Digest(root,31):x16},{Simulator.Pcg},{GC.GetTotalMemory(false)}");
            }
            Simulator.Reset();

            void Run(int count,bool measure)
            {
                int index=0;
                for(int i=0;i<count;i++)
                {
                    long repeat=measure?Stopwatch.GetTimestamp():0;
                    for(int phase=0;phase<3;phase++)
                    {
                        uint value=(uint)(phase&1);
                        root.InputPins[0].State=value;
                        for(int step=0;step<4;step++)
                        {
                            long stamp=measure?Stopwatch.GetTimestamp():0;
                            Simulator.RunSimulationStep(root,null,audio);
                            if(measure) ticks[index++]=Stopwatch.GetTimestamp()-stamp;
                        }
                        if(phase==0) continue;
                        for(int j=0;j<branches*2;j+=2)
                            if(root.OutputPins[j].State!=value || root.OutputPins[j+1].State!=(value^1))
                                throw new InvalidDataException($"branch {j/2} repeat {i} phase {phase}");
                    }
                    if(measure) spans[i]=Stopwatch.GetTimestamp()-repeat;
                }
            }
        }
    }
}
