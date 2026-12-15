#if SIM_TEST || UNITY_EDITOR
using System;
using System.Linq;
using System.IO;
using DLS.Description;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void Verify14()
        {
            using var log=new StreamWriter(folder+"/checks14.csv"){AutoFlush=true};
            log.WriteLine("test,model,size,hash");
            CheckWidth14(log);
            CheckResumes14(log);
            CheckStructural14(log);
            var rnd=new Random(447);
            foreach(int k in new[]{0,1,2,31,32,63,64,141,1023}.Concat(Enumerable.Range(0,64).Select(_=>rnd.Next(4096))))
            {
                var jump=new PcgAdvance(k);
                foreach(uint seed in new[]{0u,uint.MaxValue,(uint)rnd.Next(),(uint)rnd.Next()})
                {
                    uint s=seed;
                    for(int i=0;i<k;i++) Simulator.RandomBool(ref s);
                    Check(jump.Apply(seed)==s,"PCG prefix "+k);
                }
                log.WriteLine($"pcg,both,{k},{jump.Apply(42)}");
            }
            foreach(int n in new[]{0,1,53,63,64,65,1024,10000})
            {
                var circuit=new Circuit();
                for(int i=0;i<n;i++) circuit.Input();
                var desc=circuit.Description("inputs");
                var pins=desc.InputPins.Select(p=>new DevPinInstance(p,true)).ToArray();
                var target=pins.Select(p=>new SimPin(0,true,null)).ToArray();
                var changes=new InputChanges();
                changes.Apply(pins,target,true);
                for(int i=0;i<n;i++) pins[i].Pin.PlayerInputState=1;
                changes.Sample(pins);
                if(n!=0) pins[n-1].Pin.PlayerInputState=0;
                changes.Sample(pins);
                changes.Apply(pins,target,false);
                for(int i=0;i<n;i++) Check(target[i].State==(i==n-1?0u:1u),"dirty input "+i);
                changes.Apply(pins,target,false);
                Check(changes.Copies==2*n && pins.Length==n,"input count");
                log.WriteLine($"input,both,{n},{changes.Copies}");
            }
            var audio=new SimAudio();
            var small=new Circuit();
            var data=small.Input();
            var a=small.Gate("NAND",data,data);
            var b=small.Gate("NAND",data);
            small.Output(b);
            small.Output(small.Gate("CLOCK"));
            var port=new PinAddress(b.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
            var fixture=small.Description("wire edit");
            var trace=new ulong[152];
            foreach(bool local in new[]{false,true})
            {
                Simulator.Reset(541);
                Simulator.Model=PropagationModel.Snapshot;
                EventPlan.LocalEnabled=local;
                var root=Simulator.BuildSimChip(fixture,library);
                for(int tick=1;tick<152;tick++)
                {
                    var old=Simulator.Plan;
                    if(tick==11 || tick==101) Simulator.AddConnection(root,a,port);
                    if(tick==55 || tick==120) Simulator.RemoveConnection(root,a,port);
                    Simulator.ApplyModifications();
                    root.InputPins[0].State=(uint)(tick/4%2);
                    Simulator.RunSimulationStep(root,null,audio);
                    if(tick is 11 or 55 or 101 or 120) Check((old==Simulator.Plan)==local,$"snapshot local tick={tick} local={local} reason={old?.EditFallback}");
                    ulong hash=Digest(root,31)^Simulator.Pcg;
                    if(!local) trace[tick]=hash;
                    else Check(trace[tick]==hash,"snapshot edit "+tick);
                }
                log.WriteLine($"edit-{local},Snapshot,151,{trace.Last():x16}");
            }
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(int count in new[]{0,1,63,64,65,127,128,129,1025,4097})
            foreach(bool nested in new[]{false,true})
            {
                var graph=new Circuit();
                var x=graph.Input();
                var y=count>0?graph.Gate("CLOCK"):x;
                for(int i=1;i<count;i++) y=graph.Gate("NAND",y,x);
                graph.Output(y);
                var part=graph.Description("branch");
                var lib=library.Snapshot(part);
                lib.CacheDirectory=null;
                if(nested)
                {
                    var top=new Circuit();
                    var inlet=top.Input();
                    top.Wire(inlet,new PinAddress(999,part.InputPins[0].ID));
                    top.Output(new PinAddress(999,part.OutputPins[0].ID));
                    var wrapper=top.Description("nested");
                    wrapper.SubChips=new[]{new SubChipDescription{Name=part.Name,ID=999}};
                    lib.NotifyChipSaved(wrapper);
                    part=wrapper;
                }
                ulong expected=0;
                foreach(int path in new[]{0,1,2})
                {
                    Simulator.Reset(314);
                    Simulator.Model=model;
                    Simulator.DenseReference=path==0;
                    Simulator.Burst=path==2;
                    Simulator.stepsPerClockTransition=4;
                    var root=Simulator.BuildSimChip(part,lib);
                    ulong hash=0;
                    for(int t=0;t<6;t++)
                    {
                        root.InputPins[0].State=(uint)(t%2);
                        Simulator.RunSimulationStep(root,null,audio);
                        if(path!=0 && count>0)
                        {
                            Check(Simulator.Plan.Mixed!=null,$"missing mixed {model} {count} {nested}");
                            int stop=1;
                            Check(Simulator.RunBatch(root,null,audio,33,ref stop)==1,"wide stop");
                            int left=32;
                            while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                        }
                        else for(int i=0;i<33;i++) Simulator.RunSimulationStep(root,null,audio);
                        hash=Digest(root,hash)^Simulator.Pcg;
                        Check(Simulator.simulationFrame==(t+1)*34,"wide ticks");
                    }
                    if(path==0) expected=hash;
                    else Check(hash==expected,$"wide mismatch {model} n={count} nested={nested} {expected:x}/{hash:x}");
                }
                log.WriteLine($"{(nested?"nested":"flat")},{model},{count},{expected:x16}");
            }
            Simulator.DenseReference=false;
            Simulator.Burst=true;
            Simulator.Reset();
        }
    }
}
#endif
