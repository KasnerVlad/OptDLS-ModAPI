#if SIM_TEST || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        // Time whole windows so that timestamp reads don't dominate a tiny tick.
        static void SmallBlocks13()
        {
            using var log=new StreamWriter(folder+"/windows.csv"){AutoFlush=true};
            log.WriteLine("model,chip,variant,rep,ticks,tps,p95_window_us,hash");
            var audio=new SimAudio();
            var variants=new[]{"default","noShare","noConflicts","noEvents","noNative"};
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(var name in new[]{"XOR","ADDER-8","D-LATCH","FLIP-FLOP","TOGGLE","MEM-256","WIP2"})
            {
                var desc=library.GetChipDescription(name);
                Simulator.Model=model;
                Simulator.Pack=true;
                Simulator.stepsPerClockTransition=4;
                int length=name is "MEM-256" or "WIP2"?4:256;
                ulong expected=0;
                for(int rep=0;rep<7;rep++)
                {
                    Array.Reverse(variants);
                    foreach(string variant in variants)
                    {
                        Simulator.Reset();
                        Simulator.ShareSignals=variant!="noShare";
                        Simulator.FastConflicts=variant!="noConflicts";
                        Simulator.Native=variant!="noNative";
                        NativeLogic.Events=variant!="noEvents";
                        var root=Simulator.BuildSimChip(desc,library);
                        var timings=new long[64];
                        long elapsed=0;
                        int t=0;
                        for(int i=0;i<205;i++)
                        {
                            Drive(root,desc,++t);
                            Simulator.RunSimulationStep(root,Empty,audio);
                        }
                        for(int w=0;w<timings.Length;w++)
                        {
                            long start=Stopwatch.GetTimestamp();
                            for(int i=0;i<length;i++)
                            {
                                Drive(root,desc,++t);
                                Simulator.RunSimulationStep(root,Empty,audio);
                            }
                            elapsed+=timings[w]=Stopwatch.GetTimestamp()-start;
                        }
                        Simulator.RestoreViews();
                        ulong hash=Digest(root,1)^Simulator.Pcg;
                        if(rep==0 && variant==variants[0]) expected=hash;
                        Check(hash==expected,$"window {model} {name} {variant} hash mismatch {expected:x16}/{hash:x16}");
                        Array.Sort(timings);
                        double micros=1e6/Stopwatch.Frequency;
                        log.WriteLine($"{model},{name},{variant},{rep},{length*64},{length*64e6/(elapsed*micros):F1},{timings[60]*micros:F3},{hash:x16}");
                    }
                }
            }
            Simulator.Reset();
            Simulator.ShareSignals=Simulator.FastConflicts=Simulator.Native=NativeLogic.Events=true;
        }

        static void PackVariants()
        {
            using var csv=new StreamWriter(folder+"/pack13.csv"){ AutoFlush=true };
            csv.WriteLine("width,activity,variant,rep,us,ranks,lanes,hash");
            foreach(int width in new[]{64,512})
            foreach(int activity in new[]{0,1,10,50,100})
            {
                ulong expected=0;
                var variants=new[]{"scalar","packed","events"};
                for(int rep=0;rep<7;rep++)
                {
                    Array.Reverse(variants);
                    foreach(string variant in variants)
                    {
                        var instructions=new List<Instruction>();
                        int groups=0;
                        for(int start=0;start<width;start+=64)
                        {
                            if(variant!="scalar") instructions.Add(new Instruction{Kind=Logic.Packed,A=groups++,B=64});
                            for(int i=start;i<start+64;i++)
                                instructions.Add(new Instruction{Kind=Logic.Nand,A=i,B=width-1-i,Dest=i+width});
                        }
                        NativeLogic.Events=variant=="events";
                        using var native=new NativeLogic(instructions.ToArray(),2*width,groups);
                        ulong hash=1;
                        long elapsed=0,ranks=0,lanes=0;
                        for(int tick=0;tick<264;tick++)
                        {
                            for(int i=0;i<width;i++) if((i*71+tick*13)%100<activity) native[i]^=1u;
                            long begin=Stopwatch.GetTimestamp();
                            native.Run(true);
                            long duration=Stopwatch.GetTimestamp()-begin;
                            if(tick>=8)
                            {
                                elapsed+=duration;
                                ranks+=native.LastRanks;
                                lanes+=native.LastLanes;
                            }
                            for(int j=width;j<2*width;j++) hash=(hash^native[j])*1099511628211UL;
                        }
                        if(rep==0 && variant==variants[0]) expected=hash;
                        Check(expected==hash,"Pack64 comparison "+variant);
                        csv.WriteLine($"{width},{activity},{variant},{rep},{elapsed*1e6/Stopwatch.Frequency:F3},{ranks},{lanes},{hash:x16}");
                    }
                }
            }
            NativeLogic.Events=true;
        }

        // All variants start with independent instances. A batch holds the
        // supplied levels fixed, just like the UI boundary in Project.
        static void Performance13()
        {
            PackVariants();
            SmallBlocks13();
            using var csv=new StreamWriter(folder+"/variants.csv"){AutoFlush=true};
            csv.WriteLine("model,fixture,activity,seed,variant,rep,wall_us,ticks,tps,p95_batch_us,dispatches,hash");
            var audio=new SimAudio();
            foreach(int seed in new[]{101,619})
            {
                var rnd=new Random(seed);
                var circuit=new Circuit();
                var signal=Enumerable.Range(0,16).Select(_=>circuit.Input()).ToList();
                var clock=circuit.Gate("CLOCK");
                signal.Add(clock);
                for(int i=0;i<38;i++)
                {
                    var x=signal[rnd.Next(signal.Count)];
                    var y=signal[rnd.Next(signal.Count)];
                    signal.Add(circuit.Gate("NAND",x,y));
                }
                var target=circuit.Output(signal.Last());
                circuit.Wire(circuit.Gate("3-STATE BUFFER",signal[8],clock),target);
                for(int i=0;i<8;i++) circuit.Output(signal[signal.Count-1-i]);
                var desc=circuit.Description("random circuit");
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int activity in new[]{0,1,10,50,100})
                {
                    Simulator.Model=model;
                    var variants=new[]{"default","noShare","noConflicts","noMixed","single","managed"};
                    ulong expected=0;
                    for(int rep=0;rep<7;rep++)
                    {
                        Array.Reverse(variants);
                        foreach(string variant in variants)
                        {
                            Simulator.Reset(seed);
                            Simulator.ShareSignals=variant!="noShare";
                            Simulator.FastConflicts=variant!="noConflicts";
                            EventPlan.MixedEnabled=variant!="noMixed";
                            Simulator.Burst=variant!="managed";
                            Simulator.stepsPerClockTransition=17;
                            var root=Simulator.BuildSimChip(desc,library);
                            var samples=new long[64];
                            int stop=0;
                            void Batch()
                            {
                                int left=32;
                                while(left>0)
                                {
                                    if(variant=="single") { Simulator.RunSimulationStep(root,null,audio); left--; }
                                    else left-=Simulator.RunBatch(root,null,audio,left,ref stop);
                                }
                            }
                            for(int i=0;i<4;i++) Batch();
                            int prior=Simulator.Plan.Mixed?.Calls??0;
                            ulong hash=1;
                            long total=0;
                            for(int i=0;i<samples.Length;i++)
                            {
                                for(int j=0;j<16;j++)
                                    if((i*13+j*71+seed)%100<activity) root.InputPins[j].State^=1;
                                long start=Stopwatch.GetTimestamp();
                                Batch();
                                total+=samples[i]=Stopwatch.GetTimestamp()-start;
                                hash=Digest(root,hash)^Simulator.Pcg;
                            }
                            if(rep==0 && variant==variants[0]) expected=hash;
                            Check(expected==hash,$"variant {model} {seed} {activity} {rep} {variant}: {expected:x16}/{hash:x16}");
                            Array.Sort(samples);
                            int calls=(Simulator.Plan.Mixed?.Calls??0)-prior;
                            double unit=1e6/Stopwatch.Frequency;
                            csv.WriteLine($"{model},fanout,{activity},{seed},{variant},{rep},{unit*total:F3},2048,{2048e6/(unit*total):F1},{samples[60]*unit:F3},{calls},{hash:x16}");
                        }
                    }
                }
            }
            Simulator.Reset();
            Simulator.ShareSignals=Simulator.FastConflicts=EventPlan.MixedEnabled=Simulator.Burst=true;
            Simulator.Model=PropagationModel.SimpleDLS;
        }
    }
}
#endif
