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
        static void VerifyPorts145()
        {
            using var log=new StreamWriter(folder+"/port-work145.csv"){AutoFlush=true};
            log.WriteLine("model,size,case,mode,edit,ordered,executed,passes,binds,port_bytes,order_bytes,mixed,reason");
            var model=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            bool local=EventPlan.LocalEnabled,native=Simulator.Native,tables=Simulator.UseTables;
            bool enabled=EventPlan.StablePorts,wires=EventPlan.StableWires,timers=EventPlan.StableTimers;
            try
            {
                Simulator.stepsPerClockTransition=4;
                EventPlan.StablePorts=EventPlan.StableWires=EventPlan.StableTimers=true;
                Simulator.Native=Simulator.UseTables=false;
                Simulator.Model=PropagationModel.SimpleDLS;
                foreach(int n in new[]{129,513,4097})
                {
                    CheckPortSteps(log,n,"isolated");
                    CheckPortSteps(log,n,"after-five");
                }
                CheckPortSteps(log,65,"timers");
                CheckPortSteps(log,65,"disabled");
                CheckPortIdentity();
                Simulator.Model=PropagationModel.Snapshot;
                CheckPortSteps(log,129,"isolated");
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Native=true;
                CheckPortSteps(log,129,"native");
                Simulator.UseTables=true;
                CheckPortSteps(log,1,"lut");
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.stepsPerClockTransition=period;
                EventPlan.LocalEnabled=local;
                EventPlan.StablePorts=enabled;
                EventPlan.StableWires=wires;
                EventPlan.StableTimers=timers;
                Simulator.Native=native;
                Simulator.UseTables=tables;
            }
        }

        static void CheckPortSteps(StreamWriter log,int n,string scenario)
        {
            const int id=987654;
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            c.Output(c.Gate("NAND",x,y));
            for(int i=1;i<n;i++) c.Gate("NAND");
            if(scenario=="timers")
            {
                c.Output(c.Gate("CLOCK"));
                c.Output(c.Gate("PULSE",x));
            }
            var desc=c.Description("port steps");
            if(scenario=="timers") desc.SubChips[^1].InternalData=new uint[]{12,0,0};
            bool compiled=scenario is "native" or "lut";
            bool simple=Simulator.Model==PropagationModel.SimpleDLS;
            var expected=new (ulong hash,ulong metadata,uint pcg,long draws,int i,int j)[4,4];
            var control=new long[4];
            // 0: full compilation. 1: same logical ticks without edits. 2: candidate.
            for(int mode=0;mode<3;mode++)
            {
                Simulator.Reset(619);
                EventPlan.LocalEnabled=mode!=0;
                EventPlan.StablePorts=scenario!="disabled";
                var root=Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                void Five()
                {
                    int left=5;
                    while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                }
                root.InputPins[0].State=root.InputPins[1].State=0;
                Simulator.RunSimulationStep(root,null,audio);
                if(scenario=="timers") root.InputPins[0].State=1;
                Simulator.RunSimulationStep(root,null,audio);
                if(scenario=="after-five") Five();
                if(compiled)
                {
                    Check(Simulator.Plan.CollapsedRoot && (root.Region!=null)==(scenario=="lut"),
                        "expected compiled "+scenario);
                    // Full recompilation discards the old template at apply.
                    // Capture its last hidden sample while it still exists.
                    if(mode==0) Simulator.RestoreViews();
                }
                for(int t=0;t<4;t++)
                {
                    void Match(int phase)
                    {
                        if(mode==1) return;
                        if(phase!=0) Simulator.RestoreViews();
                        var rng=Simulator.rng;
                        var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,rng.draws,rng.i,rng.j);
                        if(mode==0) expected[t,phase]=state;
                        else Check(expected[t,phase]==state,$"port {Simulator.Model}/{scenario}/{n}/{t}/{phase} expected {expected[t,phase]} got {state}");
                    }
                    var prior=Simulator.Plan;
                    var work=prior.CheckpointWork();
                    var retained=prior.CaptureSchedule();
                    var mixed=prior.Mixed;
                    var inputs=root.InputPins;
                    var alias=root.InputPins[0].ConnectedTargetPins.FirstOrDefault()?.Driver;
                    long revision=Simulator.Revision,frame=Simulator.simulationFrame;
                    long ordered=Simulator.OrderedChildren,ops=prior.Executed,copies=prior.OrderCopies;
                    int passes=prior.OrderPasses,binds=prior.MixedBinds;
                    bool fast=mode==2 && simple && scenario!="disabled" && !(compiled && t==0);
                    if(mode!=1)
                    {
                        if(t%2==0) Simulator.AddPin(root,id,false,1);
                        else Simulator.RemovePin(root,id);
                    }
                    Simulator.ApplyModifications();
                    Check(Simulator.Revision==revision+(mode==1 ? 0 : 1) && Simulator.simulationFrame==frame,"paused port revision");
                    if(fast)
                    {
                        Check(work() && retained() && inputs==root.InputPins && mixed==prior.Mixed,"port replaced schedule "+scenario);
                        Check(root.InputPins[0].ConnectedTargetPins[0].Driver==alias,"lost alias");
                        if(t==0 && scenario=="timers") Check(prior.OrderedTimerCount==2,"missing deadlines");
                    }
                    Match(0);
                    Simulator.RunSimulationStep(root,null,audio);
                    Check(Simulator.simulationFrame==frame+1,"single step");
                    var plan=Simulator.Plan;
                    ordered=Simulator.OrderedChildren-ordered;
                    ops=plan.Executed-(plan==prior ? ops : 0);
                    copies=plan.OrderCopies-(plan==prior ? copies : 0);
                    passes=plan.OrderPasses-(plan==prior ? passes : 0);
                    if(mode==1) control[t]=ops;
                    Match(1);
                    Five();
                    Match(2);
                    Five();
                    Match(3);
                    binds=plan.MixedBinds-(plan==prior ? binds : 0);
                    if(mode==2 && !simple && scenario=="isolated")
                        Check(plan.Mixed==null && binds==0,"free port promoted pure Snapshot plan");
                    if(fast)
                    {
                        Check(ordered==0 && passes==0 && binds==0 && plan.Mixed==mixed && retained(),"port rebound "+scenario);
                        if(!compiled) Check(ops<=control[t]+1,"extra work "+scenario);
                    }
                    if(mode==2 && (scenario=="disabled" || compiled && t==0))
                        Check(ordered==n && passes==1,"missing fallback "+scenario);
                    string reason=mode==0 ? "recompile" : mode==1 ? "control" :
                        compiled && t==0 ? "expanded root" : plan.EditFallback??"interface";
                    int portBytes=mode==1 ? 0 : IntPtr.Size*(root.OutputPins.Length-(t%2==0 ? 1 : 0));
                    log.WriteLine($"{Simulator.Model},{n},{scenario},{mode},{t},{ordered},{ops},{passes},{binds},{portBytes},{copies*IntPtr.Size},{plan.Mixed!=null},{reason}");
                }
            }
            EventPlan.StablePorts=true;
        }

        static void CheckPortIdentity()
        {
            EventPlan.LocalEnabled=true;
            var audio=new SimAudio();
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var target=c.Output(x);
            c.Output(c.Gate("CLOCK"));
            var desc=c.Description("reuse");
            Simulator.Reset(619);
            var root=Simulator.BuildSimChip(desc,library);
            var pins=desc.InputPins.Select(p=>new DevPinInstance(p,true)).ToArray();
            var journal=new InputChanges();
            pins[1].Pin.PlayerInputState=1;
            Simulator.LatchInputs(root,pins,journal);
            Simulator.RunSimulationStep(root,null,audio);
            Simulator.RunSimulationStep(root,null,audio);
            var old=root.InputPins[1];
            var plan=Simulator.Plan;
            var packed=plan.Mixed;
            Check(packed!=null,"mixed root missing");
            Simulator.RemovePin(root,old.ID);
            Simulator.AddPin(root,old.ID,false,1);
            Simulator.ApplyModifications();
            var replacement=root.IndexedPort(old.ID);
            Check(!replacement.isInput && old.Generation!=replacement.Generation && packed==plan.Mixed &&
                  !packed.ContainsPort(old),"mixed retained retired input");
            Simulator.RunSimulationStep(root,null,audio);
            Simulator.RunBatch(root,null,audio,5);
            Simulator.RemovePin(root,old.ID);
            Simulator.AddPin(root,old.ID,true,1);
            Simulator.ApplyModifications();
            Simulator.LatchInputs(root,pins,journal);
            Check(root.InputPins[1].Generation!=old.Generation && root.InputPins[1].State==1 &&
                  journal.DeliveredRevision==journal.Revision,"reused ID lost latched input");
            Simulator.RunSimulationStep(root,null,audio);
            // An incompatible dependency wins even when the last command is free.
            Simulator.AddConnection(root,y,target);
            Simulator.AddPin(root,9001,false,1);
            long revision=Simulator.Revision,ordered=Simulator.OrderedChildren;
            Simulator.ApplyModifications();
            Check(Simulator.Revision==revision+1 && plan.EditFallback=="pending traversal","lost order request");
            Simulator.RunSimulationStep(root,null,audio);
            Check(Simulator.OrderedChildren==ordered+1,"conflict skipped");
            Simulator.RemoveConnection(root,y,target);
            Simulator.RemoveConnection(root,x,target);
            Simulator.RemovePin(root,target.PinOwnerID);
            Simulator.ApplyModifications();
            Simulator.RunSimulationStep(root,null,audio);
            Check(root.IndexedPort(target.PinOwnerID)==null,"retired wired port");
            Simulator.Reset();
            root=Simulator.BuildSimChip(new Circuit().Description("empty"),library);
            Simulator.RunSimulationStep(root,null,audio);
            Simulator.RunSimulationStep(root,null,audio);
            Simulator.AddPin(root,9001,false,1);
            Simulator.ApplyModifications();
            Simulator.RunSimulationStep(root,null,audio);
            Simulator.RemovePin(root,9001);
            Simulator.ApplyModifications();
            Simulator.RunSimulationStep(root,null,audio);
            Check(root.InputPins.Length+root.OutputPins.Length==0 && Simulator.Plan.OrderPasses==1,"empty interface");
        }
    }
}
#endif
