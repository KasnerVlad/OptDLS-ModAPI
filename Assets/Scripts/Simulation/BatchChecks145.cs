#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void VerifyBatchRecovery145()
        {
            using var log=new StreamWriter(folder+"/batch-check145.csv"){AutoFlush=true};
            log.WriteLine("model,size,mode,phase,revision,tick,hash,pcg,draws,due,plan_generation,mixed_generation,path,attempts,calls,burst");
            var saved=Simulator.Model;
            bool local=EventPlan.LocalEnabled,enabled=EventPlan.MixedEnabled,burst=Simulator.Burst;
            bool native=Simulator.Native,tables=Simulator.UseTables;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Native=Simulator.UseTables=false;
                Simulator.stepsPerClockTransition=4;
                foreach(var model in new[]{PropagationModel.Snapshot,PropagationModel.SimpleDLS})
                foreach(int size in new[]{63,64,65,4096})
                {
                    Simulator.Model=model;
                    var c=new Circuit();
                    var x=c.Input();
                    var clk=c.Gate("CLOCK");
                    var pulse=c.Gate("PULSE",x);
                    c.Output(pulse);
                    var ram=c.Gate("dev.RAM-8");
                    var nand=c.Gate("NAND",x,clk);
                    c.Output(nand);
                    var spare=c.Gate("NAND");
                    for(int i=5;i<size;i++) c.Gate("NAND");
                    var desc=c.Description("resume checks");
                    desc.SubChips[1].InternalData=new uint[]{13,0,0};
                    var target=new PinAddress(nand.PinOwnerID,library.GetChipDescription("NAND").InputPins[0].ID);
                    var expected=new System.Collections.Generic.List<(ulong,long,long,uint,long,int,int,long)>();
                    foreach(string mode in new[]{"rebuild","events","scalar","auto"})
                    {
                        Simulator.Reset(619);
                        EventPlan.LocalEnabled=mode!="rebuild";
                        EventPlan.MixedEnabled=mode is "scalar" or "auto";
                        Simulator.Burst=mode=="auto";
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        long revision=Simulator.Revision;
                        int phase=0,plans=0,generations=0;
                        EventPlan prior=null;
                        MixedPlan previous=null;
                        void Compare()
                        {
                            Simulator.RestoreViews();
                            var plan=Simulator.Plan;
                            var packed=plan.Mixed;
                            if(prior!=plan) plans++;
                            if(previous!=packed && packed!=null) generations++;
                            prior=plan;
                            previous=packed;
                            var rng=Simulator.rng;
                            long due=root.GetSubChipFromID(pulse.PinOwnerID).PulseDue;
                            var state=(Digest(root,1),Simulator.Revision-revision,Simulator.simulationFrame,Simulator.Pcg,rng.draws,rng.i,rng.j,due);
                            if(mode=="rebuild") expected.Add(state);
                            else Check(state==expected[phase],$"resume {model}/{size}/{mode}/{phase} expected {expected[phase]} got {state}");
                            log.WriteLine($"{model},{size},{mode},{phase++},{state.Item2},{state.Item3},{state.Item1:x16},{state.Item4},{state.Item5},{due},{plans},{generations},{plan.BatchStatus},{plan.MixedAttempts},{packed?.Calls??0},{packed?.BurstExecuted==true}");
                        }
                        void Step()
                        {
                            Simulator.RunSimulationStep(root,null,audio);
                            Compare();
                        }
                        void Batch(int count,bool interrupt=false)
                        {
                            int stop=interrupt ? 1 : 0;
                            long before=Simulator.simulationFrame;
                            do
                            {
                                int done=Simulator.RunBatch(root,null,audio,count,ref stop);
                                Check(done>0 && done<=count && (!interrupt || done==1),"invalid completed count");
                                count-=done;
                            } while(count>0 && !interrupt);
                            if(interrupt) Check(Simulator.simulationFrame==before+1,"UI stop not observed");
                            Compare();
                        }
                        root.InputPins[0].State=1;
                        Step();
                        Batch(5);
                        if(EventPlan.MixedEnabled) Check(previous?.Calls>0,"missing initial batch");
                        for(int edit=0;edit<10;edit++)
                        {
                            var current=Simulator.Plan;
                            var old=current.Mixed;
                            int tries=current.MixedAttempts;
                            long tick=Simulator.simulationFrame,rev=Simulator.Revision;
                            switch(edit)
                            {
                                case 0:
                                    Simulator.RemoveConnection(root,x,target);
                                    Simulator.AddConnection(root,x,target);
                                    break;
                                case 1:
                                    Simulator.Configure(root.GetSubChipFromID(ram.PinOwnerID),new uint[]{57,32});
                                    break;
                                case 2: Simulator.AddConnection(root,clk,target); break;
                                case 3: Simulator.RemoveConnection(root,clk,target); break;
                                case 4:
                                case 5:
                                    Simulator.RemoveSubChip(root,spare.PinOwnerID);
                                    Simulator.AddSubChip(root,library.GetChipDescription(edit==4?"CLOCK":"NAND"),library,spare.PinOwnerID,null);
                                    break;
                                case 6: Simulator.AddPin(root,82000,false,1); break;
                                case 7:
                                    Simulator.RemovePin(root,82000);
                                    Simulator.AddPin(root,82000,true,8);
                                    break;
                                case 8: Simulator.RemoveConnection(root,x,target); break;
                                case 9: Simulator.AddConnection(root,x,target); break;
                            }
                            Simulator.ApplyModifications();
                            Simulator.UpdateInPausedState();
                            Check(Simulator.simulationFrame==tick && Simulator.Revision==rev+1,"edit moved time or revision");
                            Compare();
                            bool recovering=model==PropagationModel.Snapshot && EventPlan.MixedEnabled;
                            bool retained=edit==0;
                            if(recovering) Check(current.MixedAttempts==tries && current.Mixed==(retained ? old : null),"eager or stale plan");
                            Step();
                            if(recovering) Check(current.MixedAttempts==tries,"single step bound a batch");
                            int beforeCalls=current.Mixed?.Calls??0;
                            Batch(17,true);
                            int expectedTries=tries+(retained ? 0 : 1);
                            if(recovering)
                                Check(current==Simulator.Plan && current.MixedAttempts==expectedTries &&
                                    (current.Mixed==old)==retained && current.Mixed?.Calls==beforeCalls+1 && current.Mixed.BurstExecuted==Simulator.Burst,
                                    "first eligible batch "+edit+" "+current.BatchStatus);
                            Batch(9);
                            if(recovering) Check(current.MixedAttempts==expectedTries,"duplicate bind");
                            root.InputPins[0].State^=1;
                            Step();
                        }
                    }
                }
                CheckRejectedBatch145();
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=saved;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                Simulator.Burst=burst;
                Simulator.stepsPerClockTransition=period;
                EventPlan.LocalEnabled=local;
                EventPlan.MixedEnabled=enabled;
            }
        }

        static void CheckRejectedBatch145()
        {
            Simulator.Reset(619);
            Simulator.Model=PropagationModel.Snapshot;
            var nested=new Circuit();
            var signal=nested.Output(nested.Gate("CLOCK"));
            var child=nested.Description("nested clock");
            var c=new Circuit();
            var x=c.Input();
            var output=c.Output(new PinAddress(901,signal.PinOwnerID));
            c.Wire(x,output);
            var desc=c.Description("nested conflict");
            desc.SubChips=new[]{new SubChipDescription{ID=901,Name=child.Name}};
            var lib=library.Snapshot(child);
            lib.NotifyChipSaved(child);
            var root=Simulator.BuildSimChip(desc,lib);
            var audio=new SimAudio();
            void Step()=>Simulator.RunSimulationStep(root,null,audio);
            Step();
            var plan=Simulator.Plan;
            Check(plan.BatchStatus=="nested snapshot conflict","nested refusal "+plan.BatchStatus);
            Simulator.AddPin(root,902,false,1);
            Simulator.ApplyModifications();
            Step();
            int attempts=plan.MixedAttempts;
            Simulator.RunBatch(root,null,audio,5);
            Check(plan.MixedAttempts==attempts && plan.BatchStatus=="nested snapshot conflict","free port retried refusal");
            Simulator.AddSubChip(root,library.GetChipDescription("NAND"),library,903,null);
            Simulator.ApplyModifications();
            Step();
            for(int i=0;i<4;i++) Simulator.RunBatch(root,null,audio,5);
            Check(plan.MixedAttempts==attempts+1 && plan.BatchStatus=="nested snapshot conflict","repeated refused bind");
            Simulator.RemoveConnection(root,x,output);
            Simulator.ApplyModifications();
            Step();
            Simulator.RunBatch(root,null,audio,5);
            Check(plan.Mixed?.Calls>0,"did not retry after conflict removed");
            long rev=Simulator.Revision;
            ulong state=Digest(root,1);
            Simulator.AddConnection(root,x,output);
            Simulator.EditFault=()=>throw new ApplicationException("batch rollback");
            try { Simulator.ApplyModifications(); Check(false,"fault not reached"); }
            catch(ApplicationException e) when(e.Message=="batch rollback") {}
            finally { Simulator.EditFault=null; }
            Check(Simulator.Revision==rev && Digest(root,1)==state && root.OutputPins[0].numInputConnections==1,"failed rollback");
            Simulator.RunBatch(root,null,audio,5);
            Check(Simulator.Plan.Mixed?.Calls>0,"lost batch after rollback");
        }

        // Same workload and timing boundaries in the control and candidate.
        static void BatchBench145(bool profile)
        {
            using var log=new StreamWriter(folder+"/batch145.csv"){AutoFlush=true};
            log.WriteLine("model,size,run,action,open_us,apply_us,step_us,first_us,total_us,steady_us,p95_us,prepared,applied,stepped,first,plan_kept,mixed_kept,revision,initial_calls,first_done,ticks,requests,calls,burst,attempts,binds,bind_us,refresh_us,reset_us,return_us,hash,pcg,draws,open_bytes,bytes,apply_binds,step_binds,first_binds");
            Simulator.Native=Simulator.UseTables=false;
            Simulator.stepsPerClockTransition=4;
            EventPlan.ProfileBatches=profile;
            double us=1e6/Stopwatch.Frequency;
            foreach(var model in new[]{PropagationModel.Snapshot,PropagationModel.SimpleDLS})
            {
                Simulator.Model=model;
                int size=profile || model==PropagationModel.Snapshot ? 4096 : 65;
                var c=new Circuit();
                var high=c.Input();
                var clock=c.Gate("CLOCK");
                var gate=c.Gate("NAND",clock,high);
                c.Output(gate);
                var target=new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
                for(int i=2;i<size;i++) c.Gate("NAND",clock,high);
                var desc=c.Description("batch recovery");
                var definition=library.Compiler.Compile(desc,false);
                var actions=profile ? new[]{"control","wire","rebuild","section","conflict","config","off"} :
                    new[]{"control","wire"};
                for(int run=profile ? 0 : -2;run<(profile ? 1 : 9);run++)
                foreach(string action in actions)
                {
                    Simulator.Reset(619);
                    EventPlan.LocalEnabled=true;
                    EventPlan.MixedEnabled=action!="off";
                    var audio=new SimAudio();
                    long memory=GC.GetAllocatedBytesForCurrentThread();
                    long open=Stopwatch.GetTimestamp();
                    var root=DefinitionCompiler.Instantiate(definition,-1,null);
                    root.InputPins[0].State=1;
                    Simulator.Prepare(root);
                    double openUs=(Stopwatch.GetTimestamp()-open)*us;
                    long openBytes=AllocatedSince(memory);
                    void Step()=>Simulator.RunSimulationStep(root,null,audio);
                    int Batch(int count)
                    {
                        int done=Simulator.RunBatch(root,null,audio,count);
                        Check(done>0 && done<=Math.Min(count,256),"invalid batch length");
                        return done;
                    }
                    Step();
                    for(int n=7;n>0;) n-=Batch(n);
                    var plan=Simulator.Plan;
                    var mixed=plan.Mixed;
                    Check(action=="off" || mixed?.Calls>0,"initial mixed batch missing "+model);
                    string prepared=plan.BatchStatus;
                    int initial=mixed?.Calls??0;
                    int attempts=plan.MixedAttempts,binds=plan.MixedBinds;
                    long cost=plan.BindTime,refresh=plan.RefreshTime,reset=plan.ResetTime;
                    long revision=Simulator.Revision,frame=Simulator.simulationFrame;
                    switch(action)
                    {
                        case "control": break;
                        case "section":
                            Simulator.AddSubChip(root,library.GetChipDescription("NAND"),library,90001,null);
                            Simulator.RemoveSubChip(root,90001);
                            break;
                        case "conflict":
                            Simulator.AddConnection(root,clock,target);
                            Simulator.RemoveConnection(root,clock,target);
                            break;
                        case "config":
                            Simulator.Configure(root.GetSubChipFromID(clock.PinOwnerID),Array.Empty<uint>());
                            break;
                        default:
                            EventPlan.LocalEnabled=action!="rebuild";
                            Simulator.RemoveConnection(root,high,target);
                            Simulator.AddConnection(root,high,target);
                            break;
                    }
                    memory=GC.GetAllocatedBytesForCurrentThread();
                    long start=Stopwatch.GetTimestamp();
                    Simulator.ApplyModifications();
                    long applied=Stopwatch.GetTimestamp();
                    string after=plan.BatchStatus;
                    int onApply=plan.MixedBinds-binds;
                    Step();
                    long stepped=Stopwatch.GetTimestamp();
                    var active=Simulator.Plan;
                    if(active!=plan) { attempts=binds=0; cost=refresh=reset=0; }
                    int onStep=active.MixedBinds-binds-onApply;
                    string eligible=active.BatchStatus;
                    int first=Batch(256);
                    long firstEnd=Stopwatch.GetTimestamp();
                    int onFirst=active.MixedBinds-binds-onApply-onStep;
                    string path=active.BatchStatus;
                    int requests=1;
                    for(int left=1023-first;left>0;requests++) left-=Batch(left);
                    long end=Stopwatch.GetTimestamp();
                    long bytes=AllocatedSince(memory);
                    long ticks=Simulator.simulationFrame-frame;
                    var packed=active.Mixed;
                    int calls=(packed?.Calls??0)-(mixed==packed ? initial : 0);
                    Check(ticks==1024 && Simulator.Revision-revision==(action=="control"?0:1),"batch revision");
                    ulong hash=Digest(root,1);
                    long steady=Stopwatch.GetTimestamp();
                    for(int n=1024;n>0;) n-=Batch(n);
                    double steadyUs=(Stopwatch.GetTimestamp()-steady)*us;
                    // Separate single-step control. Do not infer tick p95 from batch averages.
                    var times=new long[65];
                    for(int i=0;i<times.Length;i++)
                    {
                        long now=Stopwatch.GetTimestamp();
                        Step();
                        times[i]=Stopwatch.GetTimestamp()-now;
                    }
                    double resume=times[0]*us;
                    Array.Sort(times,1,64);
                    if(run<0) continue;
                    log.WriteLine($"{model},{size},{run},{action},{openUs:F2},{(applied-start)*us:F2},{(stepped-applied)*us:F2},{(firstEnd-stepped)*us:F2},{(end-start)*us:F2},{steadyUs:F2},{times[61]*us:F2},{prepared},{after},{eligible},{path},{plan==active},{packed!=null && mixed==packed},{Simulator.Revision-revision},{initial},{first},{ticks},{requests},{calls},{packed?.BurstExecuted==true},{active.MixedAttempts-attempts},{active.MixedBinds-binds},{(active.BindTime-cost)*us:F2},{(active.RefreshTime-refresh)*us:F2},{(active.ResetTime-reset)*us:F2},{resume:F2},{hash:x16},{Simulator.Pcg},{Simulator.rng.draws},{openBytes},{bytes},{onApply},{onStep},{onFirst}");
                }
            }
            Simulator.Reset();
        }
    }
}
#endif
