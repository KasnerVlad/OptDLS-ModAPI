#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void VerifyLeaves145()
        {
            using var log=new StreamWriter(folder+"/leaves145.csv"){AutoFlush=true};
            log.WriteLine("size,visits,marks");
            var random=new Random(145);
            foreach(int n in new[]{1,7,8,15,16,31,32,63,64,65,127,128,129,4095,4096,4097,8193})
            {
                var layout=new Tree64Layout(n);
                using var tree=new Tree64(layout);
                int visits=0,marks=0;
                var expected=new ulong[(n+63)/64];
                for(int round=0;round<50;round++)
                {
                    if(round%5==0)
                    {
                        tree.MarkAll();
                        Array.Fill(expected,ulong.MaxValue);
                        expected[^1]=ulong.MaxValue>>(63-((n-1)&63));
                    }
                    else for(int i=0;i<1+n/2;i++)
                    {
                        int index=random.Next(n);
                        expected[index>>6]|=1UL<<index;
                        tree.Mark(index);
                        tree.Mark(index);
                        marks+=2;
                    }
                    for(int j=0;j<expected.Length;j++)
                    {
                        if(expected[j]==0) continue;
                        Check(!tree.Empty && tree.FirstChunk()==j,"leaf order "+n);
                        Check(tree.TakeChunk(j)==expected[j] && !tree.Pending(j),"leaf contents "+n);
                        expected[j]=0;
                        visits++;
                    }
                    Check(tree.Empty,"leaf tail "+n);
                }
                log.WriteLine($"{n},{visits},{marks}");
            }
        }

        static void VerifyQueue145()
        {
            using var log=new StreamWriter(folder+"/queue145.csv"){AutoFlush=true};
            log.WriteLine("copies,local,ticks,hash,executed,full,partial,links");
            var c=new Circuit();
            var a=c.Input();
            var b=c.Input();
            var en=c.Input();
            var inputId=library.GetChipDescription("BUS-1").InputPins[0].ID;
            // Reawaken siblings in the current leaf while later leaves are
            // pending. A final driver may already have a delivery-only mark.
            var previous=a;
            for(int i=0;i<37;i++)
            {
                var x=c.Gate("3-STATE BUFFER",previous,en);
                var y=c.Gate("3-STATE BUFFER",b,a);
                var bus=c.Gate("BUS-1",x);
                c.Wire(y,new PinAddress(bus.PinOwnerID,inputId));
                previous=c.Gate("NAND",bus,previous);
                c.Output(previous);
            }
            var desc=c.Description("sparse bus chain");
            var audio=new SimAudio();
            const int count=601;
            var trace=new ulong[count];
            Simulator.Model=PropagationModel.SimpleDLS;
            foreach(bool copies in new[]{false,true})
            foreach(bool local in new[]{false,true})
            {
                Simulator.Reset(145);
                EventPlan.ElideBusCopies=copies;
                EventPlan.LocalLeaves=local;
                var root=Simulator.BuildSimChip(desc,library);
                for(int i=0;i<count;i++)
                {
                    root.InputPins[0].State=(uint)(i/7&1);
                    root.InputPins[1].State=(uint)(i/3&1);
                    root.InputPins[2].State=(uint)(i/19&1);
                    if(i%47==0) Simulator.Plan?.Refresh();
                    Simulator.RunSimulationStep(root,null,audio);
                    ulong hash=Digest(root,31)^Simulator.Pcg;
                    if(!copies && !local) trace[i]=hash;
                    else Check(trace[i]==hash,$"sparse bus {copies} {local} tick {i}");
                }
                var plan=Simulator.Plan;
                Check(plan.Count>128 && plan.Partial>0 && plan.Full>0 && plan.BusCount==37,"queue coverage "+plan.BusCount);
                log.WriteLine($"{copies},{local},{count},{trace[^1]:x16},{plan.Executed},{plan.Full},{plan.Partial},{plan.Links}");
            }
            // Compare both queue implementations on the same physical layout.
            // No instrumentation inside Drain. Alternate the order of the pair.
            using var cost=new StreamWriter(folder+"/cost145.csv"){AutoFlush=true};
            cost.WriteLine("round,local,ticks,elapsed,frequency,hash");
            for(int round=0;round<7;round++)
            for(int side=0;side<2;side++)
            {
                bool local=((side+round)&1)!=0;
                Simulator.Reset(145);
                EventPlan.LocalLeaves=local;
                EventPlan.ElideBusCopies=true;
                var root=Simulator.BuildSimChip(desc,library);
                const int length=4096;
                long start=0;
                for(int i=-256;i<length;i++)
                {
                    if(i==0) start=Stopwatch.GetTimestamp();
                    root.InputPins[0].State=(uint)(i/7&1);
                    root.InputPins[1].State=(uint)(i/3&1);
                    root.InputPins[2].State=(uint)(i/19&1);
                    Simulator.RunSimulationStep(root,null,audio);
                }
                long elapsed=Stopwatch.GetTimestamp()-start;
                cost.WriteLine($"{round},{local},{length},{elapsed},{Stopwatch.Frequency},{Digest(root,31)^Simulator.Pcg:x16}");
            }
        }

        static void VerifyTransfers145()
        {
            using var log=new StreamWriter(folder+"/transfers145.csv"){AutoFlush=true};
            log.WriteLine("case,size,fast,hash,bypassed,bits,groups,lanes,local");
            var audio=new SimAudio();
            bool native=Simulator.Native,tables=Simulator.UseTables,local=EventPlan.LocalEnabled;
            bool routes=EventPlan.ShortRoutes,bits=EventPlan.BitPrograms,groups=EventPlan.LaneGroups;
            Simulator.Model=PropagationModel.SimpleDLS;
            try
            {
                Simulator.Native=false;
                Simulator.UseTables=false;
                void Log(string name,int size,bool fast,ulong value)
                {
                    var p=Simulator.Plan;
                    log.WriteLine($"{name},{size},{fast},{value:x16},{p.Bypassed},{p.BitSteps},{p.GroupCalls},{p.GroupLanes},{p.LocalChanges}");
                }
                foreach(int depth in new[]{1,2,8,32})
                {
                    var c=new Circuit();
                    var input=c.Input();
                    c.Output(c.Gate("NAND",input,input));
                    var desc=c.Description("core");
                    var lib=library.Snapshot(desc);
                    for(int i=0;i<depth;i++)
                    {
                        var wrapper=new Circuit();
                        var x=wrapper.Input();
                        wrapper.Wire(x,new PinAddress(900,desc.InputPins[0].ID));
                        wrapper.Output(new PinAddress(900,desc.OutputPins[0].ID));
                        var parent=wrapper.Description("wrap"+i);
                        parent.SubChips=new[]{new SubChipDescription { ID=900, Name=desc.Name }};
                        lib.NotifyChipSaved(parent);
                        desc=parent;
                    }
                    var expected=new ulong[153];
                    foreach(bool fast in new[]{false,true})
                    {
                        Simulator.Reset(41);
                        EventPlan.ShortRoutes=fast;
                        var root=Simulator.BuildSimChip(desc,lib);
                        for(int i=0;i<expected.Length;i++)
                        {
                            root.InputPins[0].State=i%3==2 ? 0xffff0000u : (uint)(i%3);
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong hash=Digest(root,31)^Simulator.Pcg;
                            if(!fast) expected[i]=hash;
                            else Check(hash==expected[i],"route "+depth+" "+i);
                        }
                        Check(fast==(Simulator.Plan.Bypassed>0),"no shortcut "+depth);
                        Log("route",depth,fast,expected[^1]);
                    }
                }
                Simulator.UseTables=true;
                foreach(int n in new[]{1,7,8,15,16,31,32,63,64,65,127,128,129})
                {
                    var layer=new Circuit();
                    for(int i=0;i<n;i++)
                    {
                        var x=layer.Input();
                        layer.Output(layer.Gate("NAND",x,x));
                    }
                    var desc=layer.Description("lanes");
                    var expected=new ulong[128];
                    foreach(bool fast in new[]{false,true})
                    {
                        Simulator.Reset(73);
                        EventPlan.BitPrograms=EventPlan.LaneGroups=fast;
                        var root=Simulator.BuildSimChip(desc,library);
                        for(int i=0;i<expected.Length;i++)
                        {
                            for(int k=0;k<n;k++)
                                if(i%3==0 || (i%3==1 && k%2==0) || k==i%n) root.InputPins[k].State^=1;
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong hash=Digest(root,31)^Simulator.Pcg;
                            if(!fast) expected[i]=hash;
                            else Check(hash==expected[i],"lane "+n+" "+i);
                        }
                        if(fast && n>=64) Check(Simulator.Plan.GroupLanes>0,"group coverage "+n);
                        Log("lanes",n,fast,expected[^1]);
                    }
                }
                var graph=new Circuit();
                var a=graph.Input();
                var tick=graph.Gate("CLOCK");
                var b=graph.Gate("NAND",tick);
                graph.Output(b);
                var circuit=graph.Description("edit");
                var gate=library.GetChipDescription("NAND");
                var link=new PinAddress(555,gate.InputPins[0].ID);
                var output=new PinAddress(555,gate.OutputPins[0].ID);
                var to=new PinAddress(b.PinOwnerID,gate.InputPins[1].ID);
                var trace=new ulong[211];
                foreach(bool fast in new[]{false,true})
                {
                    EventPlan.LocalEnabled=fast;
                    Simulator.Reset(15);
                    var root=Simulator.BuildSimChip(circuit,library);
                    for(int i=0;i<trace.Length;i++)
                    {
                        var original=Simulator.Plan;
                        if(i%12==3)
                        {
                            Simulator.AddSubChip(root,gate,library,555,null);
                            Simulator.AddConnection(root,a,link);
                            Simulator.AddConnection(root,output,to);
                        }
                        if(i%12==9)
                        {
                            Simulator.RemoveConnection(root,output,to);
                            Simulator.RemoveConnection(root,a,link);
                            Simulator.RemoveSubChip(root,555);
                        }
                        Simulator.ApplyModifications();
                        root.InputPins[0].State=(uint)(i&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        ulong hash=Digest(root,31)^Simulator.Pcg;
                        if(!fast) trace[i]=hash;
                        else Check(hash==trace[i] && (i==0 || original==Simulator.Plan),"primitive edit "+i);
                    }
                    Log("primitive",trace.Length,fast,trace[^1]);
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
                EventPlan.ShortRoutes=routes;
                EventPlan.BitPrograms=bits;
                EventPlan.LaneGroups=groups;
            }
        }

        // Disconnect one driver while a different multi-driver bus is still
        // active. Neither former driver may close the obsolete bus again.
        static void VerifyBusEdit145()
        {
            using var log=new StreamWriter(folder+"/bus-edit145.csv"){AutoFlush=true};
            log.WriteLine("advance,local,tick,buses,edits,data,received,pcg,hash");
            var c=new Circuit();
            var a=c.Input();
            var b=c.Input();
            var x=c.Gate("NAND",a,a);
            var y=c.Gate("NAND",b,b);
            int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
            var first=c.Gate("BUS-1",x);
            var dest=new PinAddress(first.PinOwnerID,port);
            c.Wire(y,dest);
            var second=c.Gate("BUS-1",a);
            c.Wire(b,new PinAddress(second.PinOwnerID,port));
            c.Output(first);
            c.Output(second);
            var desc=c.Description("two independent buses");
            var audio=new SimAudio();
            bool prior=EventPlan.LocalEnabled;
            bool native=Simulator.Native;
            bool advance=EventPlan.Advance;
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Native=false;
            try
            {
                foreach(bool fast in new[]{false,true})
                {
                    EventPlan.Advance=fast;
                    var trace=new ulong[128];
                    foreach(bool local in new[]{false,true})
                    {
                        Simulator.Reset(145);
                        EventPlan.LocalEnabled=local;
                        var root=Simulator.BuildSimChip(desc,library);
                        var input=root.GetSimPinFromAddress(dest);
                        for(int i=0;i<trace.Length;i++)
                        {
                            var plan=Simulator.Plan;
                            if(i%8==3) Simulator.RemoveConnection(root,y,dest);
                            if(i%8==7) Simulator.AddConnection(root,y,dest);
                            Simulator.ApplyModifications();
                            root.InputPins[0].State=(uint)(i&1);
                            root.InputPins[1].State=(uint)((i&4)==0 ? i&1 : (i+1)&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong hash=Digest(root,31)^Simulator.Pcg;
                            int buses=Simulator.Plan.BusCount;
                            log.WriteLine($"{fast},{local},{i},{buses},{Simulator.Plan.LocalChanges},{input.State},{input.numInputsReceivedThisFrame},{Simulator.Pcg},{hash:x16}");
                            Check(buses==(i%8 is >=3 and <7 ? 1 : 2),"bus count "+i);
                            if(!local) trace[i]=hash;
                            else Check(trace[i]==hash && (i==0 || plan==Simulator.Plan),"stale bus after edit "+i);
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.LocalEnabled=prior;
                EventPlan.Advance=advance;
                Simulator.Native=native;
            }
        }

        static void VerifyFeedback145()
        {
            using var log=new StreamWriter(folder+"/feedback145.csv"){AutoFlush=true};
            log.WriteLine("size,compiled,ticks,calls,steps,hash");
            bool before=EventPlan.FeedbackPrograms;
            var oldModel=Simulator.Model;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                var audio=new SimAudio();
                var nand=library.GetChipDescription("NAND");
                foreach(int n in new[]{1,31,32,33,65})
                {
                    var c=new Circuit();
                    for(int k=0;k<n;k++)
                    {
                        var a=c.Gate("NAND",c.Input());
                        var b=c.Gate("NAND",c.Input(),a);
                        c.Wire(b,new PinAddress(a.PinOwnerID,nand.InputPins[1].ID));
                        c.Output(a);
                        c.Output(b);
                    }
                    var desc=c.Description("feedback program "+n);
                    var expected=new ulong[811];
                    foreach(bool compile in new[]{false,true})
                    {
                        EventPlan.FeedbackPrograms=compile;
                        Simulator.Reset(9);
                        var root=Simulator.BuildSimChip(desc,library);
                        for(int t=0;t<expected.Length;t++)
                        {
                            for(int i=0;i<root.InputPins.Length;i++)
                                root.InputPins[i].State=(i+t)%17==0?0xffff0000u:(uint)((i^t^(t>>1))&1);
                            if(t==101) Simulator.AddPin(root,996665,true,1);
                            if(t==202) Simulator.RemovePin(root,996665);
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong digest=Digest(root,31)^Simulator.Pcg;
                            if(!compile) expected[t]=digest;
                            else Check(expected[t]==digest,$"feedback {n} tick {t}");
                        }
                        var p=Simulator.Plan;
                        log.WriteLine($"{n},{compile},{expected.Length},{p.TransitionCalls},{p.TransitionSteps},{expected[^1]:x16}");
                        Check((p.TransitionSteps>0)==compile,"feedback coverage "+n);
                    }
                }
            }
            finally
            {
                EventPlan.FeedbackPrograms=before;
                Simulator.Model=oldModel;
                Simulator.Reset();
            }
        }

        static void VerifyLayout145()
        {
            using var log=new StreamWriter(folder+"/layout145.csv"){AutoFlush=true};
            log.WriteLine("case,reorder,group,moved,calls,lanes,branch_copies,ticks,hash");
            bool layout=EventPlan.ArrangeBits, lanes=EventPlan.LaneGroups, fork=EventPlan.FanoutRoutes;
            bool native=Simulator.Native,tables=Simulator.UseTables;
            var saved=Simulator.Model;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Native=false;
                Simulator.UseTables=true;
                void Record(string name,bool sort,bool group,int ticks,ulong hash)
                {
                    var p=Simulator.Plan;
                    log.WriteLine($"{name},{sort},{group},{p.MovedBits},{p.GroupCalls},{p.GroupLanes},{p.BranchCopies},{ticks},{hash:x16}");
                }
                var c=new Circuit();
                var shared=c.Input();
                var sources=new PinAddress[129];
                for(int i=0;i<sources.Length;i++) sources[i]=c.Gate(i%2==0?"NAND":"AND",shared,c.Input());
                for(int i=0;i<sources.Length;i++) c.Output(c.Gate("NAND",sources[i],sources[(i+1)%sources.Length]));
                var host=c.Description("staged lanes");
                var audio=new SimAudio();
                var expected=new ulong[403];
                foreach(bool sort in new[]{false,true})
                foreach(bool group in new[]{false,true})
                {
                    Simulator.Reset(853);
                    EventPlan.ArrangeBits=sort;
                    EventPlan.LaneGroups=group;
                    var root=Simulator.BuildSimChip(host,library);
                    for(int t=0;t<expected.Length;t++)
                    {
                        if(t==73) Simulator.AddPin(root,995551,true,1);
                        if(t==96) Simulator.RemovePin(root,995551);
                        Simulator.ApplyModifications();
                        for(int k=0;k<root.InputPins.Length;k++)
                            if(k==0 || t%5==0 || k%11==t%11) root.InputPins[k].State=(uint)((t+k)&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        ulong hash=Digest(root,31)^Simulator.Pcg;
                        if(!sort && !group) expected[t]=hash;
                        else Check(hash==expected[t],"grouping mismatch "+t);
                    }
                    Record("staged",sort,group,expected.Length,expected[^1]);
                    Check(!sort || Simulator.Plan.MovedBits>0,"no rearrangement");
                    Check(!group || Simulator.Plan.GroupCalls>0,"no groups");
                }
                Simulator.UseTables=false;
                var inner=new Circuit();
                var source=inner.Input();
                inner.Output(inner.Gate("NAND",source,source));
                inner.Output(inner.Gate("NAND",source,source));
                var sub=inner.Description("two branches");
                var lib=library.Snapshot(sub);
                var wrapper=new Circuit();
                wrapper.Wire(wrapper.Input(),new PinAddress(990,sub.InputPins[0].ID));
                foreach(var pin in sub.OutputPins) wrapper.Output(new PinAddress(990,pin.ID));
                var desc=wrapper.Description("fork");
                desc.SubChips=new[]{new SubChipDescription{ID=990,Name=sub.Name}};
                foreach(bool fast in new[]{false,true})
                {
                    Simulator.Reset(174);
                    EventPlan.FanoutRoutes=fast;
                    var root=Simulator.BuildSimChip(desc,lib);
                    for(int i=0;i<expected.Length;i++)
                    {
                        root.InputPins[0].State=i%3==2 ? 0xffff0000u : (uint)(i%3);
                        Simulator.RunSimulationStep(root,null,audio);
                        ulong hash=Digest(root,31)^Simulator.Pcg;
                        if(!fast) expected[i]=hash;
                        else Check(hash==expected[i],"fanout mismatch "+i);
                    }
                    Record("branch",false,false,expected.Length,expected[^1]);
                    Check(fast==(Simulator.Plan.BranchCopies>0),"no compiled fork");
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.ArrangeBits=layout;
                EventPlan.LaneGroups=lanes;
                EventPlan.FanoutRoutes=fork;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                Simulator.Model=saved;
            }
        }

        static void VerifyImages145()
        {
            using var log=new StreamWriter(folder+"/direct145.csv"){AutoFlush=true};
            log.WriteLine("round,hit,bindings,routes,instances,bind_us,first_us,view_us");
            var saved=Simulator.Model;
            bool pack=Simulator.Pack, native=Simulator.Native, tables=Simulator.UseTables;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Pack=Simulator.Native=Simulator.UseTables=true;
                var bank=new Circuit();
                for(int i=0;i<129;i++) bank.Output(bank.Gate("NAND",bank.Input(),bank.Input()));
                var desc=bank.Description("image bank");
                var lib=library.Snapshot(desc);
                lib.CacheDirectory=Path.Combine(folder,"scratch","direct");
                for(int depth=0;depth<3;depth++)
                {
                    var c=new Circuit();
                    foreach(var pin in desc.InputPins) c.Wire(c.Input(),new PinAddress(900,pin.ID));
                    foreach(var pin in desc.OutputPins) c.Output(new PinAddress(900,pin.ID));
                    var parent=c.Description("image parent "+depth);
                    parent.SubChips=new[]{new SubChipDescription{ID=900,Name=desc.Name}};
                    lib.NotifyChipSaved(parent);
                    desc=parent;
                }
                var audio=new SimAudio();
                Definition Load()
                {
                    lib.InvalidatePlans();
                    lib.Compiler.UseImages=true;
                    return lib.Compiler.Compile(lib.GetChipDescription(desc.Name));
                }
                string image=null;
                var reference=new ulong[64];
                for(int trial=0;trial<8;trial++)
                {
                    Simulator.Reset(74);
                    var d=Load();
                    image=Path.Combine(lib.CacheDirectory,"Compiled","Programs",d.Hash+".bin");
                    var bound=DefinitionCompiler.InstanceBindings;
                    var routes=DefinitionCompiler.RouteBindings;
                    long instances=SimChip.Instances;
                    long start=Stopwatch.GetTimestamp();
                    var root=DefinitionCompiler.OpenRoot(d,Simulator.rng,null);
                    bool direct=root.ImageView;
                    Check(direct==(trial>0),"direct image selection "+trial);
                    root.IndexView();
                    Simulator.Prepare(root);
                    long ready=Stopwatch.GetTimestamp();
                    for(int t=0;t<reference.Length;t++)
                    {
                        if(t==48)
                        {
                            Simulator.AddPin(root,987655,true,1);
                            Simulator.ApplyModifications();
                            Check(!root.ImageView,"edit kept read-only view");
                        }
                        for(int i=0;i<root.InputPins.Length;i++)
                            root.InputPins[i].State=(t+i)%7==0?0xffff0000u:(uint)((i+t/2)%2);
                        Simulator.RunSimulationStep(root,null,audio);
                        long first=Stopwatch.GetTimestamp();
                        ulong hash=Simulator.Pcg;
                        var level=root;
                        for(int k=0;k<4;k++)
                        {
                            Simulator.Plan.RestoreVisible(level);
                            foreach(var pin in level.OutputPins)
                                hash=unchecked(hash*31+pin.State+(uint)pin.latestSourceID+(uint)pin.latestSourceParentChipID);
                            if(k<3) level=level.GetSubChipFromID(900);
                        }
                        foreach(var pin in level.SubChips.OrderBy(x=>x.ID).SelectMany(x=>x.InputPins))
                            hash=unchecked(hash*31+pin.State+(uint)pin.latestSourceID);
                        if(t==0)
                        {
                            double scale=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{trial},{direct},{DefinitionCompiler.InstanceBindings-bound},{DefinitionCompiler.RouteBindings-routes},{SimChip.Instances-instances},{(ready-start)*scale:F2},{(first-ready)*scale:F2},{(Stopwatch.GetTimestamp()-first)*scale:F2}");
                        }
                        if(direct && t<48)
                            Check(DefinitionCompiler.InstanceBindings==bound && DefinitionCompiler.RouteBindings==routes,"late binding");
                        if(trial==0) reference[t]=hash;
                        else Check(reference[t]==hash,"direct image mismatch "+t);
                    }
                }
                Simulator.Reset();
                ArtifactCache.TestProfile="other capability profile";
                Check(Load().Recipe==null,"cross-profile recipe");
                ArtifactCache.TestProfile=null;
                var original=Load();
                var bytes=File.ReadAllBytes(image);
                int at=bytes.Length-original.Recipe.Outputs.Length*4-original.Recipe.Code.Length*21;
                int index=Array.FindIndex(original.Recipe.Code,o=>o.Kind==Logic.Nand);
                Check(index>=0,"missing NAND in cached fixture");
                bytes[at+index*21]=(byte)Logic.And;
                using(var sha=System.Security.Cryptography.SHA256.Create())
                    sha.ComputeHash(bytes,32,bytes.Length-32).CopyTo(bytes,0);
                int rejects=ProgramImage.RejectedRecipes;
                File.WriteAllBytes(image,bytes);
                Check(Load().Recipe==null && ProgramImage.RejectedRecipes==rejects+1,
                    "accepted rehashed valid opcode substitution");
                bytes[^1]^=1;
                File.WriteAllBytes(image,bytes);
                Check(Load().Recipe==null,"accepted corrupted recipe");
            }
            finally
            {
                ArtifactCache.TestProfile=null;
                Simulator.Reset();
                Simulator.Model=saved;
                Simulator.Pack=pack;
                Simulator.Native=native;
                Simulator.UseTables=tables;
            }
        }

        static void VerifySections145()
        {
            using var log=new StreamWriter(folder+"/sections145.csv"){AutoFlush=true};
            log.WriteLine("model,size,local,tick,ops,reused,added,removed,edit_us,hash");
            var oldModel=Simulator.Model;
            bool local=EventPlan.LocalEnabled, native=Simulator.Native, tables=Simulator.UseTables;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Native=Simulator.UseTables=false;
                var inner=new Circuit();
                var pin=inner.Input();
                var clk=inner.Gate("CLOCK");
                var a=inner.Gate("NAND",pin,clk);
                var b=inner.Gate("NAND",a);
                var tail=inner.Gate("NAND",b);
                inner.Wire(tail,new PinAddress(b.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID));
                inner.Output(tail);
                var sub=inner.Description("nested section");
                var lib=library.Snapshot(sub);
                var input=new PinAddress(987654,sub.InputPins[0].ID);
                var output=new PinAddress(987654,sub.OutputPins[0].ID);
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int n in new[]{1,65,513})
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var gate=c.Gate("NAND",c.Gate("CLOCK"));
                    c.Output(gate);
                    for(int j=0;j<n;j++) c.Output(c.Gate("NAND",x,x));
                    var target=new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID);
                    var desc=c.Description("section host");
                    var hashes=new ulong[221];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(501);
                        Simulator.Model=model;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(desc,lib);
                        var audio=new SimAudio();
                        for(int i=0;i<hashes.Length;i++)
                        {
                            var prior=Simulator.Plan;
                            int phase=i%20;
                            if(phase==3)
                            {
                                Simulator.AddSubChip(root,sub,lib,987654,null);
                                Simulator.AddConnection(root,x,input);
                                Simulator.AddConnection(root,output,target);
                            }
                            if(phase==13)
                            {
                                Simulator.RemoveConnection(root,output,target);
                                Simulator.RemoveConnection(root,x,input);
                                Simulator.RemoveSubChip(root,987654);
                            }
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            root.InputPins[0].State=(uint)(i/3&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                            var plan=Simulator.Plan;
                            ulong hash=Digest(root,31)^Simulator.Pcg;
                            if(!enabled) hashes[i]=hash;
                            else Check(hashes[i]==hash && (i==0 || plan==prior),$"section mismatch {model} n={n} tick={i} local={plan==prior}");
                            if(phase is 3 or 13)
                                log.WriteLine($"{model},{n},{enabled},{i},{plan.Count},{plan.LastReused},{plan.SectionsAdded},{plan.SectionsRemoved},{us:F2},{hash:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=oldModel;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
            }
        }

        static void VerifySparse145()
        {
            using var log=new StreamWriter(folder+"/sparse145.csv"){AutoFlush=true};
            log.WriteLine("model,size,indexed,round,ticks,visits,ns_per_tick,pcg");
            var modelBefore=Simulator.Model;
            bool enabled=EventPlan.SparseBuses,advance=EventPlan.Advance;
            try
            {
                EventPlan.Advance=true;
                foreach(int size in new[]{1,64,1024})
                {
                    var c=new Circuit();
                    int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
                    for(int i=0;i<size;i++)
                    {
                        var a=c.Input();
                        var b=c.Input();
                        var output=c.Gate("BUS-1",a);
                        c.Wire(b,new PinAddress(output.PinOwnerID,port));
                        if(i%5==2) c.Wire(c.Input(),new PinAddress(output.PinOwnerID,port));
                        c.Output(output);
                    }
                    var desc=c.Description("sparse bus bank "+size);
                    foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                    {
                        var expected=new ulong[256];
                        var audio=new SimAudio();
                        for(int round=0;round<4;round++)
                        {
                            bool indexed=round is 1 or 2;
                            Simulator.Reset(428);
                            Simulator.Model=model;
                            EventPlan.SparseBuses=indexed;
                            var root=Simulator.BuildSimChip(desc,library);
                            var pins=root.InputPins;
                            var random=new Random(123);
                            for(int t=0;t<expected.Length;t++)
                            {
                                if(t%32==0) foreach(var p in pins) p.State=0;
                                else for(int k=0;k<1+(t%9);k++)
                                    pins[random.Next(pins.Length)].State=(uint)random.Next(3) switch
                                    {2=>0xffff0000u,1=>1u,_=>0u};
                                Simulator.RunSimulationStep(root,null,audio);
                                ulong digest=Digest(root,31)^Simulator.Pcg;
                                foreach(var chip in root.SubChips)
                                {
                                    var p=chip.InputPins[0];
                                    digest=unchecked(digest*31+(ulong)p.lastUpdatedFrameIndex+
                                        (ulong)p.numInputsReceivedThisFrame*17+(uint)p.latestSourceID);
                                }
                                if(round==0) expected[t]=digest;
                                else Check(expected[t]==digest,$"sparse bus {model} n={size} frame={t}");
                            }
                            foreach(var p in pins) p.State=0;
                            for(int t=0;t<16;t++) Simulator.RunSimulationStep(root,null,audio);
                            long start=Simulator.Plan.BusVisits;
                            int ticks=32768/Math.Min(32,size);
                            long before=Stopwatch.GetTimestamp();
                            for(int t=0;t<ticks;t++) Simulator.RunSimulationStep(root,null,audio);
                            double ns=(Stopwatch.GetTimestamp()-before)*1e9/Stopwatch.Frequency/ticks;
                            long visits=Simulator.Plan.BusVisits-start;
                            log.WriteLine($"{model},{size},{indexed},{round},{ticks},{visits},{ns:F2},{Simulator.Pcg}");
                            Check(visits==(indexed ? 0L : (long)size*ticks),"bus index coverage "+model+" "+size);
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=modelBefore;
                EventPlan.SparseBuses=enabled;
                EventPlan.Advance=advance;
            }
        }

        static void Verify145()
        {
            using var log=new StreamWriter(folder+"/bus145.csv"){AutoFlush=true};
            log.WriteLine("model,width,source,serial,elide,ticks,hash,pcg,quiet,executed,links");
            bool oldElide=EventPlan.ElideBusCopies, oldAdvance=EventPlan.Advance, oldLocal=EventPlan.LocalLeaves;
            var oldModel=Simulator.Model;
            try
            {
                VerifyFeedback145();
                VerifyLayout145();
                VerifyImages145();
                VerifySections145();
                VerifySparse145();
                VerifyLeaves145();
                VerifyQueue145();
                VerifyTransfers145();
                VerifyBusEdit145();
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(bool serial in new[]{false,true})
                foreach(var bits in new[]{PinBitCount.Bit1,PinBitCount.Bit4,PinBitCount.Bit8})
                foreach(bool gates in new[]{false,true})
                {
                    if(gates && bits!=PinBitCount.Bit1) continue;
                    var c=new Circuit();
                    var a=c.Input(bits);
                    var b=c.Input(bits);
                    if(gates)
                    {
                        a=c.Gate("3-STATE BUFFER",a,c.Input());
                        b=c.Gate("3-STATE BUFFER",b,c.Input());
                    }
                    var name="BUS-"+(int)bits;
                    var result=c.Gate(name,a);
                    c.Wire(b,new PinAddress(result.PinOwnerID,library.GetChipDescription(name).InputPins[0].ID));
                    c.Output(result,bits);
                    var desc=c.Description("bus wake");
                    const int count=512;
                    var hashes=new ulong[count];
                    var pcgs=new uint[count];
                    var stamps=new long[count];
                    var counts=new int[count];
                    long baseline=0;
                    foreach(bool skip in new[]{false,true})
                    {
                        Simulator.Reset(145);
                        Simulator.Model=model;
                        EventPlan.ElideBusCopies=skip;
                        EventPlan.Advance=!serial;
                        var audio=new SimAudio();
                        var root=Simulator.BuildSimChip(desc,library);
                        var target=root.SubChips.Single(x=>ChipTypeHelper.IsBusOriginType(x.ChipType)).InputPins[0];
                        uint mask=(1u<<(int)bits)-1;
                        uint z=0xffff0000u;
                        uint[] levels={z,0,mask,(mask&0x55u)|((mask&0xaau)<<16)};
                        for(int i=0;i<count;i++)
                        {
                            // Both source orders, high impedance, equal data,
                            // partial masks, conflict, and repeated returns to idle.
                            int phase=i/8;
                            root.InputPins[0].State=levels[phase%4];
                            root.InputPins[1].State=levels[(phase/4)%4];
                            if(gates)
                            {
                                root.InputPins[2].State=(uint)((phase>>4)&1);
                                root.InputPins[3].State=(uint)((phase>>5)&1);
                            }
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong hash=Digest(root,31);
                            if(!skip)
                            {
                                hashes[i]=hash;
                                pcgs[i]=Simulator.Pcg;
                                stamps[i]=target.lastUpdatedFrameIndex;
                                counts[i]=target.numInputsReceivedThisFrame;
                            }
                            else Check(hashes[i]==hash && pcgs[i]==Simulator.Pcg &&
                                stamps[i]==target.lastUpdatedFrameIndex && counts[i]==target.numInputsReceivedThisFrame,
                                $"bus replay {model} {bits} {gates} serial={serial} tick={i}");
                        }
                        var p=Simulator.Plan;
                        log.WriteLine($"{model},{(int)bits},{(gates?"buffers":"pins")},{serial},{skip},{count},{Digest(root,31):x16},{Simulator.Pcg},{p.QuietTicks},{p.Executed},{p.Links}");
                        if(!skip) baseline=p.Executed;
                        else if(model==PropagationModel.SimpleDLS)
                            Check(p.BusCount==1 && p.Executed<baseline,$"no replay removed {bits} {gates} buses={p.BusCount}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=oldModel;
                EventPlan.Advance=oldAdvance;
                EventPlan.LocalLeaves=oldLocal;
                EventPlan.ElideBusCopies=oldElide;
            }
        }
    }
}
#endif
