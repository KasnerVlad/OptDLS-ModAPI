#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using DLS.Description;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void LocalOrderChecks()
        {
            var audio=new SimAudio();
            using var log=new StreamWriter(folder+"/local-order.csv") { AutoFlush=true };
            log.WriteLine("seed,ticks,swaps_detected_by_tick,periodic_ordered_children,pcg,hash");
            var bus=new Circuit();
            var data=bus.Input();
            var target=bus.Output(data);
            bus.Wire(bus.Gate("NOT",data),target);
            library.NotifyChipSaved(bus.Description("Order bus"));
            var inner=new Circuit();
            var x=inner.Input();
            var p=inner.Gate("PULSE",x);
            var clk=inner.Gate("CLOCK");
            var resolved=inner.Gate("Order bus",x);
            PinAddress Loop(Circuit circuit)
            {
                var gate=circuit.Gate("NOT");
                circuit.Wire(gate,new PinAddress(gate.PinOwnerID,library.GetChipDescription("NOT").InputPins[0].ID));
                return gate;
            }
            var a=Loop(inner);
            var b=Loop(inner);
            var conflict=inner.Output(a);
            inner.Wire(b,conflict);
            inner.Wire(resolved,conflict);
            inner.Output(p);
            inner.Output(clk);
            var sub=inner.Description("Order loops");
            int pulseIndex=Array.FindIndex(sub.SubChips,c=>c.ID==p.PinOwnerID);
            sub.SubChips[pulseIndex].InternalData=new uint[]{105,0,0};
            library.NotifyChipSaved(sub);
            var outer=new Circuit();
            var input=outer.Input();
            var nested=outer.Gate(sub.Name,input);
            var other=outer.Gate(sub.Name,input);
            var feedback=Loop(outer);
            outer.Output(Loop(outer));
            outer.Wire(input,new PinAddress(feedback.PinOwnerID,library.GetChipDescription("NOT").InputPins[0].ID));
            var output=outer.Output(nested);
            outer.Wire(other,output);
            outer.Wire(feedback,output);
            var desc=outer.Description("order test");
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.stepsPerClockTransition=103;
            const int ticks=1203;
            var expected=new (ulong hash,uint pcg,long draws)[ticks+1];
            foreach(int seed in new[]{1,31,5647})
            foreach(bool dense in new[]{true,false})
            {
                Simulator.Reset(seed);
                Simulator.DenseReference=dense;
                var root=Simulator.BuildSimChip(desc,library);
                int changes=0;
                long full=0;
                ulong OrderHash(SimChip c,ulong h)
                {
                    foreach(var child in c.SubChips) h=OrderHash(child,(h^(uint)child.ID)*1099511628211UL);
                    return h;
                }
                for(int t=1;t<=ticks;t++)
                {
                    root.InputPins[0].State=(uint)((t-1)%200<60 ? 1 : 0);
                    ulong prior=OrderHash(root,1);
                    Simulator.OrderedChildren=0;
                    Simulator.RunSimulationStep(root,Empty,audio);
                    Simulator.RestoreViews();
                    var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                    if(dense) expected[t]=state;
                    else
                    {
                        Check(expected[t]==state,$"local order seed={seed} tick={t} expected={expected[t]} actual={state}");
                        if(t==1) continue;
                        full+=Simulator.OrderedChildren;
                        if(OrderHash(root,1)!=prior) changes++;
                    }
                }
                if(!dense)
                {
                    Check(changes>0 && full==0,"local reorder exercised");
                    log.WriteLine($"{seed},{ticks},{changes},{full},{Simulator.Pcg},{Digest(root,1):x16}");
                }
            }
            Simulator.Reset();
            Simulator.stepsPerClockTransition=4;
        }

        // Arguments identify a workload only. No chip names enter the scheduler.
        static void OrderProbe(string name)
        {
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Pack=true;
            Simulator.stepsPerClockTransition=250;
            var desc=library.GetChipDescription(name);
            var audio=new SimAudio();
            using var csv=new StreamWriter(folder+"/order.csv") { AutoFlush=true };
            csv.WriteLine("scenario,tick,us,ordered_children,event_ops,links,ranks,pcg,draws,hash,skipped,quiet,advanced,targets,opposing");
            foreach(bool idle in new[]{true,false})
            {
                Simulator.Reset();
                var root=Simulator.BuildSimChip(desc,library);
                Simulator.Prepare(root);
                var plan=Simulator.Plan;
                var samples=new (long duration,long ordered,long ops,long links,uint pcg,long draws,ulong hash,long skipped,long quiet,long advanced,int opposing)[1003];
                for(int t=1;t<samples.Length;t++)
                {
                    Drive(root,desc,idle ? 1 : t);
                    long ops=plan.Executed,links=plan.Links;
                    Simulator.OrderedChildren=0;
                    long start=Stopwatch.GetTimestamp();
                    Simulator.RunSimulationStep(root,Empty,audio);
                    long dt=Stopwatch.GetTimestamp()-start;
                    ulong hash=0;
                    if(t<=3 || t%100 is 99 or 0 or 1 or 2)
                    {
                        Simulator.RestoreViews();
                        hash=Digest(root,14695981039346656037UL);
                    }
                    samples[t]=(dt,Simulator.OrderedChildren,plan.Executed-ops,plan.Links-links,Simulator.Pcg,Simulator.rng.draws,hash,plan.SkippedLinks,plan.QuietTicks,plan.SkippedChoices,plan.RandomBuses);
                }
                string scenario=idle ? "idle":"drive";
                for(int t=1;t<samples.Length;t++)
                {
                    var s=samples[t];
                    csv.WriteLine($"{scenario},{t},{s.duration*1e6/Stopwatch.Frequency:F3},{s.ordered},{s.ops},{s.links},{plan.Count},{s.pcg},{s.draws},{s.hash:x16},{s.skipped},{s.quiet},{s.advanced},{plan.BusCount},{s.opposing}");
                }
            }
            Simulator.Reset();
        }
    }
}
#endif
