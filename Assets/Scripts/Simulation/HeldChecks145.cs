#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void VerifyHeld145()
        {
            var saved=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            bool held=EventPlan.HeldBuses,advance=EventPlan.Advance;
            using var log=new StreamWriter(folder+"/held145.csv"){AutoFlush=true};
            log.WriteLine("model,case,serial,enabled,phase,tick,held,quiet,ops,links,callbacks,pcg,draws,hash");
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(string scenario in new[]{"stable","timer","observer","edit"})
                foreach(bool serial in new[]{false,true})
                {
                    const PinBitCount width=PinBitCount.Bit8;
                    var c=new Circuit();
                    var first=c.Input(width);
                    var second=c.Input(width);
                    var bus=c.Gate("BUS-8",first);
                    var target=new PinAddress(bus.PinOwnerID,library.GetChipDescription("BUS-8").InputPins[0].ID);
                    c.Wire(second,target);
                    c.Output(bus,width);
                    if(scenario=="timer") c.Output(c.Gate("CLOCK"));
                    var desc=c.Description("held bus");
                    var lib=library;
                    int calls=0;
                    ulong effects=0;
                    if(scenario=="observer")
                    {
                        // Root drivers precede this callback, its output is a later driver.
                        var fn=new ChipDescription { Name="bus observer",ChipType=(ChipType)9154,
                            InputPins=new[]{new PinDescription{ID=1,BitCount=width}},
                            OutputPins=new[]{new PinDescription{ID=2,BitCount=width}},
                            SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
                        c.Wire(first,new PinAddress(901,1));
                        c.Wire(new PinAddress(901,2),target);
                        desc=c.Description("observed bus");
                        lib=library.Snapshot(desc);
                        lib.CacheDirectory=null;
                        lib.NotifyChipSaved(fn);
                        desc.SubChips=desc.SubChips.Append(new SubChipDescription{Name=fn.Name,ID=901}).ToArray();
                        lib.RegisterLogic(fn.ChipType,new LogicExtension((chip,tick)=>{
                            calls++;
                            effects=unchecked(effects*31+(ulong)tick+chip.InputPins[0].State+Simulator.Pcg);
                            Simulator.RandomBool();
                            chip.OutputPins[0].State=0;
                        },"bus effects"));
                    }
                    const uint z=0xffff0000;
                    var phases=new (uint a,uint b,int ticks)[]{
                        (0,z,8),(0,z,4096),(z,0,1),(z,0,33),(z,z,19),(0x5500aau,0xaa0055u,34),
                        (255,255,12),(255,0,1),(255,255,1),(0,255,99),(z,255,257),(z,255,1),
                        (0,z,513),(1,z,1),(1,z,8)};
                    var expected=new ulong[phases.Length];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(1455);
                        Simulator.Model=model;
                        Simulator.stepsPerClockTransition=7;
                        EventPlan.HeldBuses=enabled;
                        EventPlan.Advance=!serial;
                        calls=0;
                        effects=0;
                        var audio=new SimAudio();
                        var root=Simulator.BuildSimChip(desc,lib);
                        for(int i=0;i<phases.Length;i++)
                        {
                            if(scenario=="edit" && i is 2 or 4)
                            {
                                if(i==2) Simulator.RemoveConnection(root,second,target);
                                else Simulator.AddConnection(root,second,target);
                                Simulator.ApplyModifications();
                            }
                            var (a,b,ticks)=phases[i];
                            root.InputPins[0].State=a;
                            root.InputPins[1].State=b;
                            var before=Simulator.Plan;
                            long skipped=before?.HeldBusTicks??0, ops=before?.Executed??0, links=before?.Links??0;
                            // Warm up with explicit input scans. A time-limited first
                            // batch may stop immediately after the ordered pass.
                            if(i==0)
                                for(int t=0;t<ticks;t++) Simulator.RunSimulationStep(root,null,audio);
                            else if(i==11)
                            {
                                int stop=1;
                                Check(Simulator.RunBatch(root,null,audio,256,ref stop)==1,"late yield");
                            }
                            else if(ticks==1) Simulator.RunSimulationStep(root,null,audio);
                            else while(ticks>0) ticks-=Simulator.RunBatch(root,null,audio,ticks);
                            Simulator.RestoreViews();
                            var plan=Simulator.Plan;
                            var rng=Simulator.rng;
                            long n=plan.HeldBusTicks-skipped;
                            ulong hash=plan.ActiveDigest(OrderMetadata(root,Digest(root,effects)));
                            foreach(int x in rng.table) hash=unchecked(hash*31+(uint)x);
                            hash=unchecked(hash*31+(ulong)rng.draws+(ulong)(rng.i*56+rng.j));
                            hash=unchecked(hash*31+Simulator.InitialPcg);
                            hash=unchecked(hash*31+Simulator.Pcg);
                            hash=unchecked(hash*31+(ulong)Simulator.simulationFrame*2+(Simulator.canDynamicReorderThisFrame?1u:0u));
                            string at=$"{model}/{scenario}/{serial}/{enabled}/{i}/{Simulator.simulationFrame}";
                            log.WriteLine($"{model},{scenario},{serial},{enabled},{i},{Simulator.simulationFrame},{n},{plan.QuietTicks},{plan.Executed-ops},{plan.Links-links},{calls},{Simulator.Pcg},{rng.draws},{hash:x16}");
                            if(!enabled) expected[i]=hash;
                            else Check(hash==expected[i],"held mismatch "+at);
                            if(scenario=="observer") Check(calls==Simulator.simulationFrame,"callback lost "+at);
                            if(!enabled || serial || model==PropagationModel.Snapshot || scenario is "timer" or "observer" || i==9)
                                Check(n==0,"unsafe hold "+at);
                            else if(i==1)
                            {
                                Check(n>0 && plan.Executed==ops && plan.Links==links,"empty dispatch "+at);
                                var pin=root.GetSimPinFromAddress(target);
                                Check(pin.lastUpdatedFrameIndex==Simulator.simulationFrame && pin.numInputsReceivedThisFrame==2,
                                    "stale metadata "+at);
                            }
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=saved;
                Simulator.stepsPerClockTransition=period;
                EventPlan.HeldBuses=held;
                EventPlan.Advance=advance;
            }
        }

        static void HeldBank145()
        {
            const int size=64, samples=2048;
            using var log=new StreamWriter(folder+"/wake145.csv"){AutoFlush=true};
            log.WriteLine("model,mode,pair,samples,hold_ms,wake_ms,p95_wake_us,held,hash,pcg");
            var c=new Circuit();
            var a=c.Input();
            var b=c.Input();
            int id=library.GetChipDescription("BUS-1").InputPins[0].ID;
            for(int j=0;j<size;j++)
            {
                var bus=c.Gate("BUS-1",a);
                c.Wire(b,new PinAddress(bus.PinOwnerID,id));
                c.Output(bus);
            }
            var desc=c.Description("wake bank");
            var saved=Simulator.Model;
            bool held=EventPlan.HeldBuses;
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new ulong[samples];
                    for(int pair=0;pair<7;pair++)
                    foreach(bool enabled in new[]{pair%2!=0,pair%2==0})
                    {
                        Simulator.Reset(1455);
                        Simulator.Model=model;
                        EventPlan.HeldBuses=enabled;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        root.InputPins[1].State=0xffff0000;
                        var durations=new long[samples];
                        long hold=0,wake=0,before=0;
                        ulong hash=1;
                        for(int i=-128;i<samples;i++)
                        {
                            if(i==0) before=Simulator.Plan.HeldBusTicks;
                            long start=Stopwatch.GetTimestamp();
                            int left=256;
                            while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                            long end=Stopwatch.GetTimestamp();
                            root.InputPins[0].State=(uint)(i&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            long done=Stopwatch.GetTimestamp();
                            if(i<0) continue;
                            hold+=end-start;
                            wake+=durations[i]=done-end;
                            foreach(var output in root.OutputPins)
                                Check(output.State==(uint)(i&1),"stale bank output");
                            hash=Simulator.Plan.ActiveDigest(OrderMetadata(root,Digest(root,hash^Simulator.Pcg)));
                            if(pair==0 && !enabled) expected[i]=hash;
                            else Check(hash==expected[i],"wake mismatch "+model+"/"+i);
                        }
                        Array.Sort(durations);
                        double ms=1000.0/Stopwatch.Frequency;
                        log.WriteLine($"{model},{enabled},{pair},{samples},{hold*ms:F4},{wake*ms:F4},{durations[(samples*95+99)/100-1]*ms*1000:F2},{Simulator.Plan.HeldBusTicks-before},{hash:x16},{Simulator.Pcg}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=saved;
                EventPlan.HeldBuses=held;
            }
        }
    }
}
#endif
