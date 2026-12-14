#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void ImageChecks13()
        {
            var circuit=new Circuit();
            for(int i=0;i<130;i++) circuit.Output(circuit.Gate("NAND",circuit.Input(),circuit.Input()));
            var desc=circuit.Description("large cached block");
            var sample=library.Snapshot(desc);
            sample.CacheDirectory=Path.Combine(folder,"scratch","bytecode");
            using var output=new StreamWriter(folder+"/images.csv"){AutoFlush=true};
            output.WriteLine("phase,instructions_generated,restored,graph_hits,graph_builds,hash");
            ulong reference=0;
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Native=Simulator.UseTables=true;
            Simulator.Pack=false;
            foreach(string phase in new[]{"cold","warm","invalid-op","invalid-component","options"})
            {
                Simulator.Reset(21);
                if(phase=="options") Simulator.Pack=true;
                sample.InvalidatePlans();
                sample.Compiler.UseImages=true;
                int generated=LogicBlock.Generated, restored=LogicBlock.Restored;
                int hits=ProgramImage.GraphHits, builds=ProgramImage.GraphBuilds;
                var root=Simulator.BuildSimChip(sample.GetChipDescription(desc.Name),sample);
                var audio=new SimAudio();
                ulong hash=1;
                for(int i=0;i<205;i++)
                {
                    root.InputPins[i].State=1;
                    Simulator.RunSimulationStep(root,Empty,audio);
                    Simulator.Plan.RestoreVisible(root);
                    ulong published=Digest(root,1);
                    Simulator.RestoreViews();
                    Check(published==Digest(root,1),"visible native pins "+phase+" tick "+i);
                    hash=Digest(root,hash);
                }
                if(phase=="cold") reference=hash;
                Check(hash==reference,"image divergence "+phase);
                int delta=LogicBlock.Generated-generated;
                Check((delta>0)==(phase is "cold" or "invalid-op" or "options"),"image generation "+phase);
                if(phase=="warm") Check(ProgramImage.GraphHits>hits,"missing rank image");
                if(phase=="invalid-component") Check(ProgramImage.GraphBuilds>builds,"invalid SCC accepted");
                output.WriteLine($"{phase},{delta},{LogicBlock.Restored-restored},{ProgramImage.GraphHits-hits},{ProgramImage.GraphBuilds-builds},{hash:x16}");
                if(phase is "warm" or "invalid-op")
                {
                    var layout=root.Template.Image.LayoutPath;
                    var file=phase=="warm"?Path.ChangeExtension(layout,"bin"):layout;
                    var bytes=File.ReadAllBytes(file);
                    int offset=phase=="warm"?bytes.Length-4*root.OutputPins.Length-21*root.Template.Recipe.Code.Length:48;
                    bytes[offset]=255;
                    using var sha=System.Security.Cryptography.SHA256.Create();
                    sha.ComputeHash(bytes,32,bytes.Length-32).CopyTo(bytes,0);
                    File.WriteAllBytes(file,bytes);
                }
            }
            Simulator.Reset();
        }

        static void LocalEditChecks()
        {
            using var edits=new StreamWriter(folder+"/edits.csv"){AutoFlush=true};
            edits.WriteLine("local,tick,plan_reused,components,visited,relabelled,microseconds,hash");
            var test=new Circuit();
            var input=test.Input();
            var a=test.Gate("NAND",input);
            var b=test.Gate("NAND",a,input);
            var target=new PinAddress(a.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
            var bus=test.Output(b);
            var clk=test.Gate("CLOCK");
            test.Output(test.Gate("NAND",clk,clk));
            test.Gate("dev.RAM-8");
            var desc=test.Description("two independent branches");
            var expected=new (ulong,uint,long)[310];
            var sound=new SimAudio();
            foreach(bool local in new[]{false,true})
            {
                EventPlan.LocalEnabled=local;
                Simulator.Reset(234);
                Simulator.Model=PropagationModel.SimpleDLS;
                var root=Simulator.BuildSimChip(desc,library);
                var ram=root.SubChips.Last().InternalState;
                for(int t=1;t<310;t++)
                {
                    root.InputPins[0].State=(uint)(t/7%2);
                    var old=Simulator.Plan;
                    bool change=t is 3 or 100 or 101 or 102 or 200 or 205;
                    long start=System.Diagnostics.Stopwatch.GetTimestamp();
                    if(t is 3 or 200) Simulator.AddConnection(root,b,target);
                    if(t is 102 or 205) Simulator.RemoveConnection(root,b,target);
                    if(t==100) Simulator.AddConnection(root,a,bus);
                    if(t==101) Simulator.RemoveConnection(root,a,bus);
                    if(change)
                    {
                        Simulator.ApplyModifications();
                        if(!Simulator.IsPrepared(root)) Simulator.Prepare(root);
                    }
                    double us=(System.Diagnostics.Stopwatch.GetTimestamp()-start)*1e6/System.Diagnostics.Stopwatch.Frequency;
                    Simulator.RunSimulationStep(root,Empty,sound);
                    var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                    if(!local) expected[t]=state;
                    else Check(expected[t]==state,$"local edit tick={t} expected={expected[t]} got={state}");
                    if(!change) continue;
                    var plan=Simulator.Plan;
                    Check((old==plan)==local && root.SubChips.Any(c=>c.InternalState==ram),"plan or RAM ownership");
                    if(local && t is 3 or 102 or 200 or 205) Check(plan.Graph.Changed==2,"SCC relabel range");
                    edits.WriteLine($"{local},{t},{old==plan},{plan.Components},{plan.Graph?.Visited},{plan.Graph?.Changed},{us:F3},{state.Item1:x16}");
                }
            }
            Simulator.Reset();
        }

        static void Version13Checks()
        {
            ImageChecks13();
            LocalEditChecks();
            using var csv=new StreamWriter(folder+"/mixed.csv"){ AutoFlush=true };
            using var deadlines=new StreamWriter(folder+"/deadlines.csv"){ AutoFlush=true };
            deadlines.WriteLine("model,burst,ticks,callbacks,output");
            csv.WriteLine("model,callback,burst,ticks,calls,resumes,hash,draws");
            var sound=new SimAudio();
            foreach(var mode in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(bool withCallback in new[]{false,true})
            {
                var test=new Circuit();
                var data=test.Input(PinBitCount.Bit8);
                var x=test.Input();
                var clock=test.Gate("CLOCK");
                var key=test.Gate("KEY");
                var pulse=test.Gate("PULSE",clock);
                var nand=test.Gate("NAND",key,x);
                var bus=test.Output(nand);
                test.Wire(test.Gate("3-STATE BUFFER",pulse,x),bus);
                var ram=test.Gate("dev.RAM-8",data,data,x,key,clock);
                test.Output(ram,PinBitCount.Bit8);
                test.Output(pulse);
                if(withCallback) test.Output(new PinAddress(1000,1));
                var desc=test.Description("v13-mixed");
                desc.SubChips[1].InternalData=new uint[]{'A'};
                desc.SubChips[2].InternalData=new uint[]{3,0,0};
                var isolated=library.Snapshot(desc);
                isolated.CacheDirectory=null;
                int hits=0;
                if(withCallback)
                {
                    var fn=new ChipDescription { Name="count",ChipType=(ChipType)9001,
                        InputPins=Array.Empty<PinDescription>(),OutputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                        SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
                    isolated.NotifyChipSaved(fn);
                    isolated.RegisterLogic(fn.ChipType,new LogicExtension((c,t)=>
                    {
                        hits++;
                        if(t==514) System.Threading.Thread.Sleep(5);
                        c.OutputPins[0].State=++c.InternalState[0]&1;
                    },"v13",new LogicContract(0,1,LogicEffects.State|LogicEffects.OutputEffect,LogicZPolicy.Produce,1)));
                    desc.SubChips=desc.SubChips.Append(new SubChipDescription{ Name=fn.Name,ID=1000,InternalData=new uint[1] }).ToArray();
                }
                var expected=new (ulong hash,uint pcg,long draws)[514];
                foreach(int path in new[]{0,1,2})
                {
                    hits=0;
                    Simulator.Reset(47);
                    Simulator.Model=mode;
                    Simulator.DenseReference=path==0;
                    Simulator.Burst=path==2;
                    Simulator.stepsPerClockTransition=4;
                    var root=Simulator.BuildSimChip(desc,isolated);
                    int stop=1;
                    for(int t=1;t<=257;t++)
                    {
                        root.InputPins[0].State=(uint)(t/3%8);
                        root.InputPins[1].State=(uint)(t/7%2);
                        SimKeyboardHelper.Keys=(ulong)(t/13%2);
                        if(t==1 || path==0) Simulator.RunSimulationStep(root,Empty,sound);
                        else Check(Simulator.RunBatch(root,null,sound,256,ref stop)==1,"mixed stop");
                        if(path!=0) Simulator.RestoreViews();
                        var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                        if(path==0) expected[t]=state;
                        else Check(expected[t]==state,$"mixed {mode} path={path} tick={t} expected={expected[t]} actual={state}");
                        Check(hits==(withCallback?t:0),"callback count");
                    }
                    if(path==0)
                    {
                        for(int t=258;t<=513;t++)
                        {
                            Simulator.RunSimulationStep(root,Empty,sound);
                            expected[t]=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                        }
                        continue;
                    }
                    var mixed=Simulator.Plan.Mixed;
                    Check(mixed!=null && mixed.Calls==256*(withCallback?2:1),"mixed dispatch count");
                    int before=mixed.Calls;
                    stop=0;
                    Check(Simulator.RunBatch(root,null,sound,256,ref stop)==256,"mixed uninterrupted batch");
                    Simulator.RestoreViews();
                    Check((Digest(root,1),Simulator.Pcg,Simulator.rng.draws)==expected[513],"mixed final state "+mode);
                    Check(mixed.Calls-before==(withCallback?257:1) && hits==(withCallback?513:0),"mixed resume");
                    Check(!Simulator.Burst || mixed.BurstExecuted,"mixed Burst not dispatched");
                    csv.WriteLine($"{mode},{withCallback},{mixed.BurstExecuted},513,{mixed.Calls},{mixed.Callbacks},{Digest(root,1):x16},{Simulator.rng.draws}");
                    if(withCallback)
                    {
                        Check(root.OutputPins.Last().State==1,"missing callback output before deadline");
                        int completed=Simulator.RunBatch(root,null,sound,256,ref stop);
                        Simulator.RestoreViews();
                        uint output=root.OutputPins.Last().State;
                        deadlines.WriteLine($"{mode},{mixed.BurstExecuted},{completed},{hits-513},{output}");
                        Check(completed==1 && hits==514 && Simulator.simulationFrame==514 && output==0,
                              "slow callback must yield after one committed tick");
                    }
                }
            }
            Simulator.Reset();
            SimKeyboardHelper.Keys=0;
            Simulator.DenseReference=false;
            Simulator.Burst=true;
            Simulator.Model=PropagationModel.SimpleDLS;
        }
    }
}
#endif
