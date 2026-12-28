#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    internal sealed partial class EventPlan
    {
        internal long BoundSteps;
        internal ulong ActiveDigest(ulong h)
        {
            foreach(var op in ActiveCode)
            {
                var (now,later,due)=Scheduled(op);
                h=(h^(now?1UL:0)^(later?2UL:0)^(op.DeliveryOnly?4UL:0))*1099511628211UL;
                h=(h^(ulong)due)*1099511628211UL;
                foreach(var pin in op.Write)
                    h=(h^(pin.Sent ? (1UL<<32)|pin.SentValue : 0))*1099511628211UL;
                if(op.Region!=null) h=op.Region.SampleDigest(h);
            }
            return h;
        }
    }

    public static partial class SimulationTests
    {
        static void VerifyActive145()
        {
            bool old=EventPlan.BoundFeedback,programs=EventPlan.FeedbackPrograms;
            var saved=Simulator.Model;
            using var log=new StreamWriter(folder+"/latch145.csv");
            log.WriteLine("model,callback,mode,tick,hash,pcg,draws,calls,bound_steps");
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(bool observe in new[]{false,true})
                {
                    var c=new Circuit();
                    var d=c.Input();
                    var enable=c.Input();
                    var reset=c.Input();
                    var second=c.Input();
                    var one=c.Gate("D-LATCH",d,enable);
                    c.Output(one);
                    c.Output(c.Gate("D-LATCH",second,enable));
                    c.Output(c.Gate("FLIP-FLOP",d,enable));
                    // Active-low reset goes straight to the cross-coupled
                    // NANDs. No clock or edge detector is involved.
                    var q=c.Gate("NAND",d);
                    var inv=c.Gate("NAND",reset,q);
                    var input=new PinAddress(q.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
                    c.Wire(inv,input);
                    c.Output(q);
                    c.Output(inv);
                    var desc=c.Description("active latch");
                    int calls=0;
                    var lib=library;
                    if(observe)
                    {
                        const int id=8011;
                        var fn=new ChipDescription { Name="latch observer",ChipType=(ChipType)9153,
                            InputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                            OutputPins=new[]{new PinDescription{ID=2,BitCount=PinBitCount.Bit1}},
                            SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
                        c.Wire(one,new PinAddress(id,1));
                        c.Output(new PinAddress(id,2));
                        desc=c.Description("observed latch");
                        lib=library.Snapshot(desc);
                        lib.CacheDirectory=null;
                        lib.NotifyChipSaved(fn);
                        desc.SubChips=desc.SubChips.Append(new SubChipDescription{Name=fn.Name,ID=id}).ToArray();
                        lib.RegisterLogic(fn.ChipType,new LogicExtension((chip,tick)=>
                        {
                            calls++;
                            chip.OutputPins[0].State=chip.InputPins[0].State;
                        },"observe latch"));
                    }
                    var expected=new (ulong,uint,long,int,int,int)[128];
                    foreach(string mode in new[]{"plain","previous","bound"})
                    {
                        Simulator.Reset(931);
                        Simulator.Model=model;
                        EventPlan.FeedbackPrograms=mode!="plain";
                        EventPlan.BoundFeedback=mode=="bound";
                        var audio=new SimAudio();
                        var root=Simulator.BuildSimChip(desc,lib);
                        calls=0;
                        for(int t=0;t<expected.Length;t++)
                        {
                            // The two copies store opposite values. D changes twice
                            // during one high level, then pulses for one tick.
                            uint data=t is >=16 and <32 or 53 or >=80 ? 1u : 0u;
                            root.InputPins[0].State=data;
                            root.InputPins[1].State=t<64 || t==89 ? 1u : 0u;
                            root.InputPins[2].State=t is 72 or >=100 and <110 ? 0u : 1u;
                            root.InputPins[3].State=data^1;
                            if(t==90) Simulator.RemoveConnection(root,inv,input);
                            if(t==94) Simulator.AddConnection(root,inv,input);
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            if(t%7==0) Simulator.RestoreViews();
                            if(t is 15 or 31 or 47 or 79)
                                Check(root.OutputPins[0].State==data && root.OutputPins[1].State==(data^1),
                                      $"independent latch {model}/{t}");
                            if(t==108) Check(root.OutputPins[3].State==0 && root.OutputPins[4].State==1,"async reset");
                            var rng=Simulator.rng;
                            var p=Simulator.Plan;
                            var state=(p.ActiveDigest(Digest(root,1)),Simulator.Pcg,rng.draws,rng.i,rng.j,calls);
                            if(mode=="plain") expected[t]=state;
                            else Check(state==expected[t],$"latch state {model}/{observe}/{mode}/{t}");
                            Check(calls==(observe?t+1:0),"lost observation");
                            if(observe || model==PropagationModel.Snapshot) Check(p.BoundSteps==0,"unsafe feedback");
                            log.WriteLine($"{model},{observe},{mode},{t},{state.Item1:x16},{Simulator.Pcg},{rng.draws},{calls},{p.BoundSteps}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=saved;
                EventPlan.FeedbackPrograms=programs;
                EventPlan.BoundFeedback=old;
            }
        }
    }
}
#endif
