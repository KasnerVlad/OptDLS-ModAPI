#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void CheckActivity14()
        {
            using var log=new StreamWriter(folder+"/activity.csv"){AutoFlush=true};
            log.WriteLine("model,stimulus,activity,rep,quiet,ticks,tps,p95_us,wake_us,sleep_us,quiet_ticks,quiet_spans,longest,executed,skipped_ranks,hash");
            var audio=new SimAudio();
            var circuit=new Circuit();
            for(int i=0;i<100;i++)
            {
                var x=circuit.Input();
                circuit.Output(circuit.Gate("NAND",x,x));
            }
            circuit.Output(circuit.Gate("CLOCK"));
            var desc=circuit.Description("activity");
            Simulator.stepsPerClockTransition=509;
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(bool spatial in new[]{true,false})
            foreach(int activity in new[]{0,1,10,50,100})
            {
                Simulator.Model=model;
                ulong expected=0;
                for(int rep=0;rep<7;rep++)
                for(int pass=0;pass<2;pass++)
                {
                    bool quiet=(rep+pass)%2==0;
                    EventPlan.Quiet=quiet;
                    Simulator.Reset(727);
                    var root=Simulator.BuildSimChip(desc,library);
                    for(int i=0;i<125;i++) Simulator.RunSimulationStep(root,null,audio);
                    var plan=Simulator.Plan;
                    var samples=new long[2000];
                    long executed=plan.Executed, before=plan.QuietTicks;
                    long total=0,wake=0,sleep=0;
                    int runs=0,longest=0,current=0,wakes=0,asleep=0;
                    ulong hash=1;
                    for(int i=0;i<samples.Length;i++)
                    {
                        // Compare a fixed fraction of pins each tick with whole
                        // input banks toggled on the same fraction of ticks.
                        int count=spatial ? activity : (i*37%100<activity ? 100 : 0);
                        for(int j=0;j<count;j++) root.InputPins[(i+j)%100].State^=1;
                        long prior=plan.Executed;
                        long start=System.Diagnostics.Stopwatch.GetTimestamp();
                        Simulator.RunSimulationStep(root,null,audio);
                        long elapsed=System.Diagnostics.Stopwatch.GetTimestamp()-start;
                        total+=samples[i]=elapsed;
                        if(prior==plan.Executed)
                        {
                            if(current++==0) runs++;
                            longest=Math.Max(current,longest);
                            sleep+=elapsed;
                            asleep++;
                        }
                        else
                        {
                            if(current!=0) { wake+=elapsed; wakes++; }
                            current=0;
                        }
                        hash=unchecked(hash*1099511628211UL^root.OutputPins[i%100].State^Simulator.Pcg);
                    }
                    hash=Digest(root,hash);
                    if(rep==0 && pass==0) expected=hash;
                    Check(expected==hash,$"activity {model} {activity} {rep} {quiet}");
                    Array.Sort(samples);
                    double us=1e6/System.Diagnostics.Stopwatch.Frequency;
                    long done=plan.Executed-executed;
                    long skipped=plan.Count*samples.Length-done;
                    log.WriteLine($"{model},{(spatial?"pins":"ticks")},{activity},{rep},{quiet},{samples.Length},{1e6*samples.Length/(us*total):F1},{us*samples[1899]:F3},{us*wake/Math.Max(wakes,1):F4},{us*sleep/Math.Max(asleep,1):F4},{plan.QuietTicks-before},{runs},{longest},{done},{skipped},{hash:x16}");
                }
            }
            EventPlan.Quiet=true;
            Simulator.Reset();
        }

        static void CheckStructural14(TextWriter log)
        {
            var audio=new SimAudio();
            var branch=new Circuit();
            var inPin=branch.Input();
            var clock=branch.Gate("CLOCK");
            branch.Output(branch.Gate("NAND",clock,inPin));
            var dep=branch.Description("nested-timed");
            var isolated=library.Snapshot(dep);
            var gate=library.GetChipDescription("NAND");
            var graph=new Circuit();
            var x=graph.Input();
            var a=graph.Gate("NAND",x,x);
            var b=graph.Gate("NAND",x);
            var other=graph.Gate("NAND",x);
            var wire=new PinAddress(b.PinOwnerID,gate.InputPins[1].ID);
            var self=new PinAddress(other.PinOwnerID,gate.InputPins[1].ID);
            var entry=new PinAddress(999,dep.InputPins[0].ID);
            var exit=new PinAddress(999,dep.OutputPins[0].ID);
            graph.Output(b);
            graph.Output(other);
            var desc=graph.Description("nested-edit");
            desc.SubChips=desc.SubChips.Append(new SubChipDescription{Name=dep.Name,ID=999}).ToArray();
            isolated.NotifyChipSaved(desc);
            var trace=new ulong[316];
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(bool local in new[]{false,true})
            {
                EventPlan.LocalEnabled=local;
                Simulator.Reset(335);
                Simulator.Model=model;
                var root=Simulator.BuildSimChip(desc,isolated);
                for(int tick=1;tick<trace.Length;tick++)
                {
                    var old=Simulator.Plan;
                    if(tick==3) Simulator.AddPin(root,2001,true,1);
                    if(tick==4) Simulator.AddPin(root,2002,false,1);
                    if(tick==5) Simulator.RemovePin(root,2002);
                    if(tick==6) Simulator.RemovePin(root,2001);
                    if(model==PropagationModel.SimpleDLS)
                    {
                        if(tick==21) Simulator.AddConnection(root,a,entry);
                        if(tick==35) Simulator.AddConnection(root,exit,wire);
                        if(tick==71) Simulator.RemoveConnection(root,a,entry);
                        if(tick==96) Simulator.RemoveConnection(root,exit,wire);
                        if(tick==97) Simulator.AddConnection(root,other,self);
                        if(tick==210) Simulator.RemoveConnection(root,other,self);
                    }
                    Simulator.ApplyModifications();
                    root.InputPins[0].State=(uint)(tick/7%2);
                    Simulator.RunSimulationStep(root,null,audio);
                    if(local && tick>1) Check(old==Simulator.Plan,$"local plan {model} {tick} {old?.EditFallback}");
                    ulong hash=Digest(root,17)^Simulator.Pcg^(ulong)Simulator.rng.draws;
                    if(!local) trace[tick]=hash;
                    else Check(trace[tick]==hash,$"structural {model} {tick} {hash:x16} expected {trace[tick]:x16}");
                }
                log.WriteLine($"structural-{local},{model},{Simulator.Plan.LocalChanges},{trace.Last():x16}");
            }
            EventPlan.LocalEnabled=true;
            Simulator.Reset();
        }

        static void CheckWidth14(TextWriter log)
        {
            var rng=new Random(101);
            int saved=NativeLogic.DenseWidth;
            foreach(int width in new[]{1,4,8,16})
            foreach(int n in new[]{0,1,width-1,width,width+1,2*width-1,2*width,2*width+1})
            {
                int length=1024+n;
                int first=length*2+1;
                var ops=new Instruction[length];
                for(int i=0;i<length;i++)
                {
                    int lane=i%64;
                    ops[i]=new Instruction { Kind=(Logic)(i/64%5),Dest=first+i,
                        A=i<64?i+1:first+i-64,B=lane<16?1:lane<32?length+i+1:rng.Next(1,length) };
                }
                NativeLogic.DenseWidth=0;
                using var baseline=new NativeLogic(ops,first+length,0);
                NativeLogic.DenseWidth=width;
                using var trial=new NativeLogic(ops,first+length,0);
                if(width>1) Check(trial.VectorLanes>0,"missing vector tiles");
                ulong hash=1;
                for(int t=0;t<12;t++)
                {
                    for(int i=1;i<first;i++)
                        if((i+t)%3==0) baseline[i]=trial[i]=(uint)rng.Next();
                    baseline.Run(false,false);
                    trial.Run(true,t%3!=2);
                    for(int i=first;i<first+length;i++)
                    {
                        Check(baseline[i]==trial[i],"SIMD tail or event handoff");
                        hash=unchecked(hash*1099511628211UL^trial[i]);
                    }
                }
                log.WriteLine($"vector-{width},both,{n},{hash:x16}");
            }
            NativeLogic.DenseWidth=saved;
        }

        static void CheckResumes14(TextWriter log)
        {
            var graph=new Circuit();
            var x=graph.Input();
            var y=graph.Gate("CLOCK");
            for(int i=0;i<137;i++) y=graph.Gate("NAND",y,x);
            graph.Output(y);
            graph.Output(new PinAddress(8001,1));
            graph.Output(new PinAddress(8002,1));
            var desc=graph.Description("wide effect");
            var isolated=library.Snapshot(desc);
            var fn=new ChipDescription { Name="side effect",ChipType=(ChipType)9014,
                InputPins=Array.Empty<PinDescription>(),OutputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
            isolated.NotifyChipSaved(fn);
            var children=desc.SubChips.ToList();
            children.Insert(64,new SubChipDescription{Name=fn.Name,ID=8001,InternalData=new uint[1]});
            children.Add(new SubChipDescription{Name=fn.Name,ID=8002,InternalData=new uint[1]});
            desc.SubChips=children.ToArray();
            int effects=0;
            bool fail=false;
            isolated.RegisterLogic(fn.ChipType,new LogicExtension((c,t)=>
            {
                effects++;
                if(fail) throw new ApplicationException("controlled failure");
                c.OutputPins[0].State=++c.InternalState[0]&1;
            },"v14",new LogicContract(0,1,LogicEffects.State|LogicEffects.OutputEffect,LogicZPolicy.Produce,1)));
            var audio=new SimAudio();
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                Simulator.Reset(332);
                Simulator.Model=model;
                effects=0; fail=false;
                var root=Simulator.BuildSimChip(desc,isolated);
                Simulator.RunSimulationStep(root,null,audio);
                var plan=Simulator.Plan.Mixed;
                Check(plan!=null,"wide extension not scheduled");
                int left=100;
                while(left>1) left-=Simulator.RunBatch(root,null,audio,left);
                if(left==1) Simulator.RunSimulationStep(root,null,audio);
                Check(effects==202 && Simulator.simulationFrame==101,"lost callback");
                log.WriteLine($"callbacks,{model},{effects},{Digest(root,1):x16}");
                fail=true;
                try { Simulator.RunBatch(root,null,audio,5); Check(false,"swallowed callback"); }
                catch(ApplicationException e) when(e.Message=="controlled failure") {}
                try { Simulator.RunBatch(root,null,audio,5); Check(false,"replayed failed callback"); }
                catch(InvalidOperationException e) when(e.Message.Contains("failed logic callback")) {}
                Check(effects==203,"repeated irreversible callback");
            }
            Simulator.Reset();
        }
    }
}
#endif
