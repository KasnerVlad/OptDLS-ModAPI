#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal static bool ProfileDrivers;
        internal static long DriverRefresh,DriverReset,DriverBind,DriverPrefix;
        internal static long DriverTickStart,DriverTickEnd,DriverRotationEnd,DriverMetadataEnd;
        internal int PendingRanks()
        {
            int count=0;
            for(int r=current.FirstRank();r>=0;r=current.FirstAtOrAfter(r+1)) count++;
            return count;
        }
    }

    public static partial class SimulationTests
    {
        static void VerifyLocalDrivers145()
        {
            using var log=new StreamWriter(folder+"/local-drivers145.csv"){AutoFlush=true};
            log.WriteLine("model,neighbours,conflicts,reverse,command,source,add,ordered,pending,executed,second,batch,copies,reason,pcg,hash");
            var model=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            bool local=EventPlan.LocalEnabled,native=Simulator.Native,tables=Simulator.UseTables;
            try
            {
                Simulator.Native=Simulator.UseTables=false;
                Simulator.stepsPerClockTransition=4;
                Simulator.Model=PropagationModel.SimpleDLS;
                CheckFixedDrivers145();
                CheckInputLeaves145();
                foreach(var propagation in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    Simulator.Model=propagation;
                    foreach(bool reverse in new[]{false,true})
                    {
                        foreach(int n in new[]{0,63,512,4096}) DriverSequence(log,n,0,reverse);
                        foreach(int count in new[]{1,64,1024}) DriverSequence(log,0,count,reverse);
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.stepsPerClockTransition=period;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
            }
        }

        static void CheckInputLeaves145()
        {
            // Fanout crosses the first leaf. Exercise both a sparse change
            // and a dense wake, including the ordinary vector dispatcher.
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var first=c.Gate("NAND",x);
            c.Output(first);
            for(int i=0;i<130;i++) c.Gate("NAND",y,y);
            var port=new PinAddress(first.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
            var desc=c.Description("input leaves");
            var expected=new (ulong,ulong,uint,long)[12];
            foreach(bool local in new[]{false,true})
            {
                Simulator.Reset(1456);
                EventPlan.LocalEnabled=local;
                var root=Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                for(int t=0;t<expected.Length;t++)
                {
                    if(t==2) Simulator.AddConnection(root,x,port);
                    if(t==4) Simulator.AddConnection(root,y,port);
                    if(t==6) Simulator.RemoveConnection(root,y,port);
                    if(t==8) Simulator.RemoveConnection(root,x,port);
                    Simulator.ApplyModifications();
                    root.InputPins[0].State=(uint)(t&1);
                    root.InputPins[1].State=(uint)(t/2&1);
                    long leaves=Simulator.Plan?.InputLeaves??0;
                    Simulator.RunSimulationStep(root,null,audio);
                    var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                    if(!local) expected[t]=state;
                    else
                    {
                        Check(state==expected[t],"input leaf state "+t);
                        if(t==3 && EventPlan.LocalDrivers && EventPlan.LocalLeaves && EventPlan.StableWires)
                            Check(Simulator.Plan.InputLeaves>leaves,"missed input leaf");
                        if(t==5) Check(Simulator.Plan.InputLeaves==leaves,"conflict entered input leaf");
                    }
                }
            }
        }

        static void CheckFixedDrivers145()
        {
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var first=c.Gate("NAND",x,y);
            var second=c.Gate("NAND",x,first);
            var last=c.Gate("NAND",second,y);
            c.Output(last);
            var nand=library.GetChipDescription("NAND");
            var head=new PinAddress(first.PinOwnerID,nand.InputPins[0].ID);
            var end=new PinAddress(last.PinOwnerID,nand.InputPins[0].ID);
            var desc=c.Description("fixed peer and cycle");
            var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[20];
            foreach(bool local in new[]{false,true})
            {
                EventPlan.LocalEnabled=local;
                Simulator.Reset(1456);
                var root=Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                for(int t=0;t<expected.Length;t++)
                {
                    switch(t)
                    {
                        case 2: Simulator.AddConnection(root,first,end); break;
                        case 3: Simulator.AddConnection(root,x,end); break;
                        case 5: Simulator.RemoveConnection(root,x,end); break;
                        case 6: Simulator.RemoveConnection(root,first,end); break;
                        case 8: Simulator.AddConnection(root,last,head); break;
                        case 12: Simulator.RemoveConnection(root,last,head); break;
                    }
                    long before=Simulator.OrderedChildren;
                    Simulator.ApplyModifications();
                    root.InputPins[0].State=(uint)(t&1);
                    root.InputPins[1].State=(uint)(t/2&1);
                    Simulator.RunSimulationStep(root,null,audio);
                    var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                    if(!local) expected[t]=state;
                    else
                    {
                        Check(expected[t]==state,"fixed driver order "+t);
                        if(t is 8 or 12) Check(Simulator.OrderedChildren>before && Simulator.Plan.EditFallback!=null,"cycle fallback");
                        if(t is 2 or 3 or 5 or 6 && EventPlan.LocalDrivers && EventPlan.BranchWires &&
                           EventPlan.StableWires && EventPlan.EventBuses && EventPlan.SparseBuses && Simulator.FastConflicts)
                            Check(Simulator.OrderedChildren==before,"fixed driver traversed "+t);
                    }
                }
            }
        }

        static void DriverSequence(StreamWriter log,int n,int count,bool reverse)
        {
            const int seed=1456;
            var random=new Random(seed);
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var z=c.Input();
            var gate=c.Gate("NAND",z);
            c.Output(gate);
            int port=library.GetChipDescription("NAND").InputPins[1].ID;
            var target=new PinAddress(gate.PinOwnerID,port);
            for(int i=0;i<n;i++) c.Gate("NAND");
            for(int i=0;i<count;i++)
            {
                var neighbour=c.Gate("NAND",z,x);
                c.Wire(y,new PinAddress(neighbour.PinOwnerID,port));
            }
            if(n==63) c.Output(c.Gate("CLOCK"));
            var desc=c.Description("local driver generator");
            var commands=new System.Collections.Generic.List<int>{1,2,2,-2,-1,-2,2,1,3,-3,-1,-2};
            // Replay an inverse pair and redo it at the current simulation
            // time. Duplicate edges are removed in connection order.
            for(int i=0;i<(n==0 && count==1 ? 24 : 1);i++)
            {
                int a=random.Next(1,4),b=random.Next(1,4);
                commands.AddRange(new[]{a,b,-b,b,-a,-b});
            }
            var inputs=new uint[commands.Count,3];
            for(int t=0;t<commands.Count;t++)
            for(int j=0;j<3;j++)
                inputs[t,j]=t==1 ? 1u : t==2 ? 0xffff0000u :
                    random.Next(3)==0 ? 0xffff0000u : (uint)random.Next(2);
            bool simple=Simulator.Model==PropagationModel.SimpleDLS;
            bool fast=simple && EventPlan.LocalDrivers && EventPlan.EventBuses && EventPlan.SparseBuses &&
                EventPlan.StableWires && Simulator.FastConflicts && (n!=63 || EventPlan.StableTimers);
            var expected=new (ulong hash,ulong metadata,uint pcg,long draws,int i,int j,long frame)[commands.Count,4];
            foreach(bool local in new[]{false,true})
            {
                Simulator.Reset(seed);
                EventPlan.LocalEnabled=local;
                var root=Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                var pins=reverse ? new[]{y,x,z} : new[]{x,y,z};
                Simulator.RunSimulationStep(root,null,audio);
                Simulator.RunSimulationStep(root,null,audio);
                var receiver=root.GetSimPinFromAddress(target);
                long generation=receiver.Generation,retained=0;
                for(int t=0;t<commands.Count;t++)
                {
                    void Match(int phase)
                    {
                        var rng=Simulator.rng;
                        var actual=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,rng.draws,rng.i,rng.j,Simulator.simulationFrame);
                        if(!local) expected[t,phase]=actual;
                        else if(expected[t,phase]!=actual)
                        {
                            File.WriteAllText(folder+"/driver-prefix.txt",$"{Simulator.Model} seed={seed} n={n} conflicts={count} reverse={reverse} phase={phase} tick={Simulator.simulationFrame}\n"+string.Join(",",commands.GetRange(0,t+1)));
                            Check(false,$"driver {Simulator.Model}/{n}/{count}/{reverse}/{t}/{phase} {expected[t,phase]} vs {actual}");
                        }
                    }
                    for(int j=0;j<3;j++) root.InputPins[j].State=inputs[t,j];
                    int command=commands[t];
                    var address=pins[Math.Abs(command)-1];
                    var pin=root.GetSimPinFromAddress(address);
                    var plan=Simulator.Plan;
                    int pending=plan.PendingRanks();
                    long ordered=Simulator.OrderedChildren,ops=plan.Executed,copies=plan.OrderCopies;
                    if(command>0) Simulator.AddConnection(root,address,target);
                    else Simulator.RemoveConnection(root,address,target);
                    Simulator.ApplyModifications();
                    Match(0);
                    if(t==2) retained=pin.EdgeGeneration(pin.ConnectedTargetPins.Length-1);
                    if(t==3) Check(pin.EdgeGeneration(pin.ConnectedTargetPins.Length-1)==retained,"parallel generation");
                    Check(root.GetSimPinFromAddress(target).Generation==generation,"receiver replaced");
                    Simulator.RunSimulationStep(root,null,audio);
                    Match(1);
                    long step=plan.Executed;
                    Simulator.RunSimulationStep(root,null,audio);
                    Match(2);
                    long second=plan.Executed;
                    for(int left=7;left>0;) left-=Simulator.RunBatch(root,null,audio,left);
                    Match(3);
                    if(!local) continue;
                    ordered=Simulator.OrderedChildren-ordered;
                    Check(plan==Simulator.Plan,"driver edit replaced plan");
                    log.WriteLine($"{Simulator.Model},{n},{count},{reverse},{t},{address.PinOwnerID},{command>0},{ordered},{pending},{step-ops},{second-step},{plan.Executed-second},{plan.OrderCopies-copies},{plan.EditFallback},{Simulator.Pcg},{Digest(root,1):x16}");
                    if(fast)
                    {
                        Check(ordered==0,$"unexpected driver traversal {n}/{count}/{t}: {plan.EditFallback}");
                        if(n>=512 && t>=1)
                            Check((t==1 || pending<=3) && step-ops<=pending+3 && second-step<=3 &&
                                plan.Executed-second<=21,"delayed traversal "+t);
                    }
                }
                if(!local) continue;
                long revision=Simulator.Revision,frame=Simulator.simulationFrame;
                var work=Simulator.Plan.CheckpointWork();
                var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                int applied=0;
                Simulator.EditFault=()=>{ if(++applied==2) throw new ApplicationException("driver abort"); };
                try
                {
                    Simulator.AddConnection(root,x,target);
                    Simulator.AddConnection(root,y,target);
                    Simulator.ApplyModifications();
                    Check(false,"missing injected driver failure");
                }
                catch(ApplicationException ex) when(ex.Message=="driver abort") { }
                finally { Simulator.EditFault=null; }
                Check(work() && revision==Simulator.Revision && frame==Simulator.simulationFrame &&
                    receiver.numInputConnections==0 && state==(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws),
                    "driver rollback");
                Simulator.RunSimulationStep(root,null,audio);
            }
        }

        static void DriverBench145(bool profile)
        {
            EventPlan.ProfileDrivers=profile;
            var args=Environment.GetCommandLineArgs();
            int index=Array.IndexOf(args,"-driverSamples");
            int samples=index<0 ? 31 : int.Parse(args[index+1]);
            bool isolated=Array.IndexOf(args,"-isolatedPort")>=0;
            bool compact=Array.IndexOf(args,"-compactTrace")>=0;
            bool series=Array.IndexOf(args,"-driverSeries145")>=0;
            if(samples<=0 || series && (isolated || compact || profile))
                throw new ArgumentException("Invalid driver benchmark options");
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Native=Simulator.UseTables=false;
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var gate=c.Gate("NAND",x);
            c.Output(gate);
            for(int i=0;i<4096;i++) c.Gate("NAND");
            var target=new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
            var desc=c.Description("driver edit");
            // In the timing series only reuse the immutable definition. Each
            // trial still has a new root, plan, ports, audio and random state.
            var definition=series ? library.Compiler.Compile(desc,false) : null;
            var rows=new (long apply,long step,long ordered,long executed,long copied,int passes,int binds,
                ulong hash,ulong metadata,uint pcg,long draws)[9];
            using var log=new StreamWriter(folder+"/drivers145.csv");
            log.WriteLine("run,tick,open,first,apply,step,total,ordered,executed,copied,passes,binds,refresh,reset,bind,prefix,bytes,hash,metadata,pcg,draws");
            using var stages=profile ? new StreamWriter(folder+"/port-stages145.csv") : null;
            stages?.WriteLine("run,tick,apply,entry,tick_body,rotate,stamp,exit,total,mixed");
            for(int run=-3;run<samples;run++)
            {
                Simulator.Reset(619);
                long start=Stopwatch.GetTimestamp();
                var root=series ? DefinitionCompiler.Instantiate(definition,-1,null) : Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                long opened=Stopwatch.GetTimestamp();
                Simulator.RunSimulationStep(root,null,audio);
                long first=Stopwatch.GetTimestamp()-opened;
                Simulator.RunSimulationStep(root,null,audio);
                var edited=series ? root.GetSimPinFromAddress(target).parentChip : null;
                for(int t=37;t<=45;t++)
                {
                    var plan=Simulator.Plan;
                    long ordered=Simulator.OrderedChildren,executed=plan.Executed,copies=plan.OrderCopies;
                    int passes=plan.OrderPasses,binds=plan.MixedBinds;
                    switch(t)
                    {
                        case 37: Simulator.AddConnection(root,y,target); Simulator.RemoveConnection(root,y,target); break;
                        case 39: Simulator.AddConnection(root,y,target); break;
                        case 40: if(!isolated) Simulator.AddConnection(root,x,target); break;
                        case 41: Simulator.RemoveConnection(root,y,target); break;
                        case 42: if(!isolated) Simulator.RemoveConnection(root,x,target); break;
                        case 43: Simulator.AddPin(root,987654,false,1); break;
                        case 44: Simulator.RemovePin(root,987654); break;
                    }
                    root.InputPins[0].State=(uint)(t&1);
                    root.InputPins[1].State=t%3==0 ? 0xffff0000u : (uint)(t/2&1);
                    EventPlan.DriverRefresh=EventPlan.DriverReset=EventPlan.DriverBind=EventPlan.DriverPrefix=0;
                    if(profile) EventPlan.DriverTickStart=0;
                    long alloc=GC.GetAllocatedBytesForCurrentThread();
                    long before=Stopwatch.GetTimestamp();
                    Simulator.ApplyModifications();
                    long applied=Stopwatch.GetTimestamp();
                    if(t<45) Simulator.RunSimulationStep(root,null,audio);
                    else for(int left=128;left>0;) left-=Simulator.RunBatch(root,null,audio,left);
                    long end=Stopwatch.GetTimestamp();
                    long bytes=AllocatedSince(alloc);
                    Check(plan==Simulator.Plan,"lost plan");
                    if(series)
                    {
                        // Do not traverse all independent neighbours twice or
                        // format CSV between adjacent latency measurements.
                        // Record the edited chip, root output and generators
                        // on every step, plus the entire graph after the batch.
                        ulong hash=t==45 ? Digest(root,1) : PinHash(Digest(edited,1),root.OutputPins[0]);
                        ulong meta=t==45 ? OrderMetadata(root,1) : OrderMetadata(edited,1);
                        rows[t-37]=(applied-before,end-applied,Simulator.OrderedChildren-ordered,
                            plan.Executed-executed,plan.OrderCopies-copies,plan.OrderPasses-passes,
                            plan.MixedBinds-binds,hash,meta,Simulator.Pcg,Simulator.rng.draws);
                        continue;
                    }
                    if(profile && run>=0 && EventPlan.DriverTickStart!=0)
                        stages.WriteLine($"{run},{t},{applied-before},{EventPlan.DriverTickStart-applied},{EventPlan.DriverTickEnd-EventPlan.DriverTickStart},{EventPlan.DriverRotationEnd-EventPlan.DriverTickEnd},{EventPlan.DriverMetadataEnd-EventPlan.DriverRotationEnd},{end-EventPlan.DriverMetadataEnd},{end-before},{plan.Mixed!=null}");
                    if(run>=0 && (!compact || t==45)) log.WriteLine($"{run},{t},{opened-start},{first},{applied-before},{end-applied},{end-before},{Simulator.OrderedChildren-ordered},{plan.Executed-executed},{plan.OrderCopies-copies},{plan.OrderPasses-passes},{plan.MixedBinds-binds},{EventPlan.DriverRefresh},{EventPlan.DriverReset},{EventPlan.DriverBind},{EventPlan.DriverPrefix},{bytes},{Digest(root,1):x16},{OrderMetadata(root,1):x16},{Simulator.Pcg},{Simulator.rng.draws}");
                }
                if(series && run>=0)
                    for(int i=0;i<rows.Length;i++)
                    {
                        var r=rows[i];
                        log.WriteLine($"{run},{37+i},{opened-start},{first},{r.apply},{r.step},{r.apply+r.step},{r.ordered},{r.executed},{r.copied},{r.passes},{r.binds},0,0,0,0,-1,{r.hash:x16},{r.metadata:x16},{r.pcg},{r.draws}");
                    }
            }
            Simulator.Reset();
            EventPlan.ProfileDrivers=false;
        }
    }
}
#endif
