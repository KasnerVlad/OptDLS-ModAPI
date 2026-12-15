#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void TailAndConflictChecks()
        {
            using var report=new StreamWriter(folder+"/tails.csv"){AutoFlush=true};
            report.WriteLine("burst,width,groups,changes,checks");
            foreach(bool burst in new[]{false,true})
            foreach(int width in new[]{1,2,31,63,64,65,127,128,129})
            {
                var code=new System.Collections.Generic.List<Instruction>();
                int groups=0;
                for(int start=0;start<width;start+=64)
                {
                    int n=Math.Min(width-start,64);
                    if(n>1) code.Add(new Instruction { Kind=Logic.Packed,A=groups++,B=n });
                    for(int lane=0;lane<n;lane++)
                    {
                        int i=start+lane;
                        code.Add(new Instruction { Kind=Logic.Nand,A=i,B=width-1-i,Dest=width+i });
                    }
                }
                using var program=new NativeLogic(code.ToArray(),2*width,groups);
                int changes=0;
                for(int t=0;t<70;t++)
                {
                    int index=t%2==0 ? t%width : width-1-(t%width);
                    program[index]^=t%3==0 ? 0xffff0000u : 1u;
                    program.Run(burst);
                    changes+=program.LastLanes;
                    for(int i=0;i<width;i++)
                        Check(program[width+i]==(1u^(program[i]&program[width-1-i]&1)),"packed tail");
                }
                report.WriteLine($"{burst},{width},{groups},{changes},{70*width}");
            }

            using var conflicts=new StreamWriter(folder+"/conflicts.csv"){AutoFlush=true};
            conflicts.WriteLine("model,drivers,ticks,reused,pcg,hash");
            var audio=new SimAudio();
            var expected=new (ulong hash,uint pcg,long draws)[206];
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(int n in new[]{1,2,3,15,64,65})
            {
                var circuit=new Circuit();
                var first=circuit.Input(PinBitCount.Bit8);
                var target=circuit.Output(first,PinBitCount.Bit8);
                for(int i=1;i<n;i++) circuit.Wire(circuit.Input(PinBitCount.Bit8),target);
                var extra=circuit.Output(first,PinBitCount.Bit8);
                circuit.Wire(circuit.Input(PinBitCount.Bit8),extra);
                var desc=circuit.Description("contention");
                Simulator.Model=model;
                foreach(bool dense in new[]{true,false})
                {
                    Simulator.Reset(23);
                    Simulator.DenseReference=dense;
                    var node=Simulator.BuildSimChip(desc,library);
                    for(int tick=1;tick<=205;tick++)
                    {
                        for(int j=0;j<node.InputPins.Length;j++)
                            node.InputPins[j].State=j==n ? 255u : (tick/20%5) switch
                            {
                                0=>0xffff0000u,1=>0u,2=>(uint)(j%2)*255u,
                                3=>j%2==0?0x005500aau:0x00aa0055u,
                                _=>j%2==0?0xffff0001u:0x00fa0003u
                            };
                        Simulator.RunSimulationStep(node,Empty,audio);
                        var state=(Digest(node,1),Simulator.Pcg,Simulator.rng.draws);
                        if(dense) expected[tick]=state;
                        else Check(state==expected[tick],$"contention {model} drivers={n} tick={tick}");
                    }
                    if(dense) continue;
                    int reused=Simulator.Plan.ReusedResolutions;
                    if(model==PropagationModel.Snapshot) Check(reused>0,"deterministic resolver not reused");
                    conflicts.WriteLine($"{model},{n},205,{reused},{Simulator.Pcg},{Digest(node,1):x16}");
                }
            }
            Simulator.Reset();
            Simulator.Model=PropagationModel.SimpleDLS;
        }

        static void CheckCancelledCompile(TextWriter log)
        {
            var circuit=new Circuit();
            var pins=Enumerable.Range(0,12).Select(_=>circuit.Input()).ToArray();
            circuit.Output(circuit.Gate("NAND",pins[0],pins[1]));
            var desc=circuit.Description("cancel during table");
            var isolated=library.Snapshot(desc);
            isolated.CacheDirectory=null;
            isolated.InvalidatePlans();
            var source=isolated.GetChipDescription(desc.Name);
            var def=isolated.Compiler.Compile(source);
            int checks=0;
            var scratch=DefinitionCompiler.Instantiate(def,-1,null);
            try
            {
                TruthTable.Create(scratch,def,()=>
                {
                    if(++checks==2) throw new OperationCanceledException();
                });
                throw new Exception("LUT cancellation ignored");
            }
            catch(OperationCanceledException) { Check(checks==2,"LUT checkpoint count"); }
            isolated.InvalidatePlans();
            int visits=0;
            try
            {
                isolated.Compiler.Compile(source,true,()=>
                {
                    if(++visits==2) throw new OperationCanceledException();
                });
                throw new Exception("Child compilation cancellation ignored");
            }
            catch(OperationCanceledException) { Check(visits==2,"child checkpoint count"); }
            var retry=isolated.Compiler.Compile(source);
            Check(retry.Table.rowCount==4096 && retry.Table.values.SequenceEqual(def.Table.values),
                "cancelled compiler retained incomplete definition");
            log.WriteLine("Cancelled child compilation and LUT after 64 rows, retried 4096 rows OK");
        }

        static void OpeningChecks()
        {
            TailAndConflictChecks();
            using var log=new StreamWriter(folder+"/opening-checks.txt"){AutoFlush=true};
            CheckCancelledCompile(log);
            using(var csv=new StreamWriter(folder+"/kernel.csv"))
            {
                csv.WriteLine("burst,width,first_ranks,idle_ranks,one_ranks,active_lanes");
                foreach(bool burst in new[]{false,true})
                foreach(int n in new[]{2,31,63,64})
                {
                    var ops=new Instruction[2*(n+1)];
                    for(int j=0;j<2;j++)
                    {
                        int header=j*(n+1);
                        ops[header]=new Instruction { Kind=Logic.Packed,A=j,B=n,Shift=j,Mask=unchecked((uint)-2) };
                        for(int i=0;i<n;i++)
                            ops[header+i+1]=new Instruction { Kind=Logic.Xor,A=2+n*j+i,B=1,Dest=2+n*(j+1)+i };
                    }
                    using var program=new NativeLogic(ops,2+3*n,2);
                    program[1]=1;
                    program.Run(burst);
                    int initialRanks=program.LastRanks;
                    program.Run(burst);
                    int idle=program.LastRanks;
                    program[1+n]=1;
                    program.Run(burst);
                    Check(initialRanks==2 && idle==0 && program.LastRanks==2 && program.LastLanes==2,"event lanes");
                    for(int i=0;i<n;i++) Check(program[2+2*n+i]==(i==n-1?1u:0u),"sparse output");
                    csv.WriteLine($"{burst},{n},{initialRanks},{idle},{program.LastRanks},{program.LastLanes}");
                }
            }
            Simulator.Reset();
            Simulator.Model=PropagationModel.SimpleDLS;
            var graph=new Circuit();
            var input=graph.Input();
            var clk=graph.Gate("CLOCK");
            var first=graph.Gate("NAND",input,clk);
            var second=graph.Gate("NAND",first,first);
            var bus=graph.Output(second);
            graph.Wire(first,bus);
            var chip=Simulator.BuildSimChip(graph.Description("shared"),library);
            var sound=new SimAudio();
            for(int i=0;i<8;i++) Simulator.RunSimulationStep(chip,Empty,sound);
            var plan=Simulator.Plan;
            Check(plan.SharedSlots>=3 && plan.Deliveries>0,"signal sharing or replay");
            log.WriteLine($"Shared slots {plan.SharedSlots}, conflict deliveries {plan.Deliveries}, components {plan.Components}");
            Simulator.Reset();
            Check(chip.SubChips.All(c=>c.InputPins.All(p=>p.Driver==null)),"slot lifetime");
            var layer=new Circuit();
            for(int i=0;i<129;i++) layer.Output(layer.Gate("NAND",layer.Input(),layer.Input()));
            var full=layer.Description("batch");
            Simulator.Native=Simulator.UseTables=true;
            foreach(bool burst in new[]{false,true})
            {
                Simulator.Burst=burst;
                Simulator.Reset(37);
                var batch=Simulator.BuildSimChip(full,library);
                Simulator.RunSimulationStep(batch,Empty,sound);
                var random=Simulator.rng.Fork();
                Check(Simulator.Plan.CanBatch,"full circuit native eligibility");
                int requests=0;
                for(int n=0;n<5;n++)
                {
                    batch.InputPins[n*2].State=batch.InputPins[n*2+1].State=1;
                    if(n==4) requests=1;
                    int done=Simulator.RunBatch(batch,null,sound,256,ref requests);
                    Check(done==(requests!=0?1:256) && batch.OutputPins[n].State==0,"batch output");
                    uint expected=0;
                    for(int i=0;i<done;i++) expected=(uint)random.Next();
                    Check(expected==Simulator.Pcg && random.draws==Simulator.rng.draws &&
                        random.table.SequenceEqual(Simulator.rng.table),"batch RNG state");
                }
            }
            Simulator.Reset();
            log.WriteLine("C# and Burst full circuit batches, synchronous stop and RNG state OK");
            var custom=(ChipType)9999;
            var primitive=new ChipDescription
            {
                Name="stateful",ChipType=custom,SubChips=Array.Empty<SubChipDescription>(),
                InputPins=Array.Empty<PinDescription>(),OutputPins=new[]{new PinDescription { ID=1,BitCount=PinBitCount.Bit1 }},
                Wires=Array.Empty<WireDescription>()
            };
            var mods=new ChipLibrary(Array.Empty<ChipDescription>(),new[]{primitive});
            mods.RegisterLogic(custom,new LogicExtension((c,t)=>c.OutputPins[0].State=++c.InternalState[0]&1,"one"));
            var mod=new ChipDescription { Name="wrapper",InputPins=Array.Empty<PinDescription>(),
                OutputPins=Array.Empty<PinDescription>(),Wires=Array.Empty<WireDescription>(),
                SubChips=new[]{new SubChipDescription { ID=1,Name=primitive.Name,InternalData=new uint[1] }} };
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                Simulator.Reset();
                Simulator.Model=model;
                var node=Simulator.BuildSimChip(mod,mods);
                for(int i=1;i<=205;i++)
                {
                    Simulator.RunSimulationStep(node,Empty,sound);
                    Check(node.SubChips[0].InternalState[0]==i,"unknown contract skipped "+model+" "+i);
                }
            }
            Simulator.Model=PropagationModel.SimpleDLS;
            log.WriteLine("Unknown extension contract ran every tick in both models");
            var test=new Circuit();
            var x=test.Input();
            var clock=test.Gate("CLOCK");
            var and=test.Gate("AND",x,clock);
            test.Output(and);
            test.Gate("dev.RAM-8");
            var desc=test.Description("opening fixture");
            var audio=new SimAudio();
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.stepsPerClockTransition=4;
            Simulator.UseTables=true;
            var hashes=new ulong[202];
            foreach(bool lazy in new[]{false,true})
            {
                Simulator.Reset();
                var root=DefinitionCompiler.Instantiate(library.Compiler.Compile(desc,false),-1,null,null,null,lazy);
                Check(root.SubChips.Any(c=>c.Closed)==lazy,"lazy eligibility");
                for(int t=1;t<=201;t++)
                {
                    root.InputPins[0].State=(uint)(t%2);
                    Simulator.RunSimulationStep(root,Empty,audio);
                    if(t<103) continue;
                    Simulator.RestoreViews();
                    var hash=Digest(root,1)^Simulator.Pcg;
                    if(lazy) Check(hashes[t]==hash,"lazy restore "+t);
                    else hashes[t]=hash;
                }
            }
            Simulator.Reset();
            log.WriteLine("Lazy LUT expansion matches full instance order, pins and RAM at ticks 103-201");
            var cacheDir=Path.Combine(folder,"scratch","images");
            var sample=library.Snapshot(library.GetChipDescription("XOR"));
            sample.CacheDirectory=cacheDir;
            Definition Load()
            {
                sample.InvalidatePlans();
                sample.Compiler.UseImages=true;
                return sample.Compiler.Compile(sample.GetChipDescription("XOR"));
            }
            var cold=Load();
            int hits=ProgramImage.Hits;
            var warm=Load();
            Check(ProgramImage.Hits>hits && warm.Table.values.SequenceEqual(cold.Table.values),"binary hit");
            var path=Path.Combine(cacheDir,"Compiled","Programs",cold.Hash+".bin");
            File.WriteAllBytes(path,new byte[]{1,2,3});
            Check(Load().Table.values.SequenceEqual(cold.Table.values) && new FileInfo(path).Length>64,"binary recovery");
            log.WriteLine("Binary image warm reload and truncated file recovery OK");
            // A regular file in the directory position makes all cache writes
            // fail deterministically without touching user permissions.
            string blocked=Path.Combine(folder,"scratch","unwritable");
            File.WriteAllText(blocked,"keep");
            sample.CacheDirectory=blocked;
            var warning=Simulator.CacheWarning;
            Simulator.CacheWarning=null;
            var fallback=Load();
            Check(fallback.Table.values.SequenceEqual(cold.Table.values) &&
                File.ReadAllText(blocked)=="keep" && Simulator.CacheWarning!=null,"cache write fallback");
            Simulator.CacheWarning=warning;
            log.WriteLine("Unavailable cache directory preserved source logic and blocking file");
            var saved=library.CacheDirectory;
            var settings=new ProjectDescription { ProjectName="MainTest",Prefs_SimPaused=true,DeterministicSeed=1 };
            var project=new Project(settings,library){audioState=new AudioState()};
            library.CacheDirectory=folder+"/cache";
            library.InvalidatePlans();
            using var started=new ManualResetEventSlim();
            using var resume=new ManualResetEventSlim();
            project.OpeningBarrier=()=>{ started.Set(); if(!resume.Wait(10000)) throw new TimeoutException(); };
            var dev=DevChipInstance.LoadFromDescriptionTest(library.GetChipDescription("XOR"),library).devChip;
            project.SetNewActiveDevChip(dev);
            project.RefreshOpening();
            project.StartSimulation();
            try
            {
                Check(started.Wait(10000),"worker started");
                using(project.EnterFrame(true))
                {
                    dev.DeleteWire(dev.Wires.Last());
                    dev.GetInputPins()[0].Pin.PlayerInputState=1;
                    project.RefreshOpening();
                    project.advanceSingleSimStep=true;
                }
                resume.Set();
                var timer=Stopwatch.StartNew();
                while(true)
                {
                    using(project.EnterFrame())
                    {
                        if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                        if(project.CompletedTick==1)
                        {
                            Check(project.DiscardedPlans==1 && project.rootSimChip.Template==null && project.rootSimChip.InputPins.Concat(project.rootSimChip.SubChips.SelectMany(c=>c.OutputPins)).Sum(p=>p.ConnectedTargetPins.Length)==dev.Wires.Count,
                                "stale build replaced edits");
                            Check(project.rootSimChip.GetSimPinFromAddress(dev.GetInputPins()[0].Pin.Address).State==1,"latched input");
                            break;
                        }
                    }
                    Check(timer.ElapsedMilliseconds<15000,"edited load timeout");
                    Thread.Sleep(1);
                }
                log.WriteLine("Rewire while loading discarded one obsolete plan, preserved input and executed one queued step");
                SimChip Reopen()
                {
                    using(project.EnterFrame())
                    {
                        var view=DevChipInstance.LoadFromDescriptionTest(library.GetChipDescription("XOR"),library).devChip;
                        project.SetNewActiveDevChip(view);
                        project.RefreshOpening();
                    }
                    timer.Restart();
                    while(timer.ElapsedMilliseconds<15000)
                    {
                        using(project.EnterFrame())
                        {
                            if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                            if(!project.IsOpening) return project.rootSimChip;
                        }
                        Thread.Sleep(1);
                    }
                    throw new TimeoutException("Reopening a prepared graph");
                }
                var original=Reopen();
                var reopened=Reopen();
                Check(project.ReusedGraphs==1 && original.Template==reopened.Template &&
                    original!=reopened && original.InputPins[0]!=reopened.InputPins[0],"reopen isolation");
                using(project.EnterFrame()) library.NotifyChipSaved(library.GetChipDescription("XOR"));
                var revised=Reopen();
                Check(project.ReusedGraphs==1 && revised.Template!=original.Template,"library version invalidation");
                log.WriteLine("Reused a compiled graph with isolated pins and invalidated it on library change");
                started.Reset();
                resume.Reset();
                using(project.EnterFrame())
                {
                    project.SetNewActiveDevChip(DevChipInstance.LoadFromDescriptionTest(library.GetChipDescription("AND"),library).devChip);
                    project.RefreshOpening();
                    project.description.RequestedSteps=17;
                    project.RequestSteps();
                    project.advanceSingleSimStep=true;
                    Check(project.PendingSteps==17,"requested opening steps");
                }
                Check(started.Wait(10000),"second opening blocked");
                using(project.EnterFrame())
                {
                    project.SetNewActiveDevChip(DevChipInstance.LoadFromDescriptionTest(library.GetChipDescription("XOR"),library).devChip);
                    project.RefreshOpening();
                    Check(project.PendingSteps==0 && !project.advanceSingleSimStep,"commands leaked across roots");
                }
                resume.Set();
                timer.Restart();
                while(true)
                {
                    using(project.EnterFrame())
                    {
                        if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                        if(!project.IsOpening)
                        {
                            Check(project.DiscardedPlans==2 && project.CompletedTick==1 &&
                                project.rootSimChip.Template==revised.Template,"superseded root published");
                            break;
                        }
                    }
                    Check(timer.ElapsedMilliseconds<15000,"root switch timeout");
                    Thread.Sleep(1);
                }
                log.WriteLine("Switching the opening root discarded the old plan, 17 requests and one step");
            }
            finally
            {
                resume.Set();
                project.NotifyExit();
                library.CacheDirectory=saved;
                library.InvalidatePlans();
            }
            Check(NativeLogic.Live==0 && Tree64.Live==0 && Calendar.Live==0,"cancelled plan leak");
        }
    }
}
#endif
