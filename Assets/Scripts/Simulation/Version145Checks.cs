#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;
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
                    if(round%3==0)
                    for(int i=0;i<n/4+1;i++)
                    {
                        int rank=random.Next(n);
                        bool set=(expected[rank>>6]&(1UL<<rank))!=0;
                        Check(tree.Unmark(rank)==set && !tree.Unmark(rank),"arbitrary unmark");
                        expected[rank>>6]&=~(1UL<<rank);
                    }
                    for(int sample=0;sample<12;sample++)
                    {
                        int rank=random.Next(n+1), hit=rank;
                        while(hit<n && (expected[hit>>6] & (1UL<<hit))==0) hit++;
                        Check(tree.FirstAtOrAfter(rank)==(hit<n ? hit : -1),"ready successor "+n+"/"+rank);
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
                foreach(int active in new[]{n,0,1,n/2,63,64,65,127,4095,4096,n-1})
                {
                    if(active>n) continue;
                    tree.MarkAll();
                    tree.MarkPrefix(active);
                    for(int i=0;i<active;i++)
                        Check(tree.Take(tree.FirstChunk())==i,"dense prefix "+n+"/"+active);
                    Check(tree.Empty,"stale marks beyond active ranks");
                }
                tree.Mark(n-1);
                for(int start=0;start<n;start++)
                    Check(tree.FirstAtOrAfter(start)==n-1,"long gap before final mark");
                Check(tree.FirstAtOrAfter(n)==-1,"successor beyond end");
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
            bool bound=EventPlan.BoundFeedback;
            using var states=new StreamWriter(folder+"/active145.csv"){AutoFlush=true};
            states.WriteLine("kind,size,mode,ticks,bound_steps,state");
            using var log=new StreamWriter(folder+"/feedback145.csv"){AutoFlush=true};
            log.WriteLine("size,compiled,ticks,calls,steps,hash,kind");
            bool before=EventPlan.FeedbackPrograms, previousTables=EventPlan.FeedbackTables;
            var oldModel=Simulator.Model;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                var audio=new SimAudio();
                EventPlan.FeedbackTables=true;
                foreach(string kind in new[]{"NAND","AND"})
                foreach(int n in new[]{1,31,32,33,65})
                {
                    var gate=library.GetChipDescription(kind);
                    var c=new Circuit();
                    for(int k=0;k<n;k++)
                    {
                        var a=c.Gate(kind,c.Input());
                        var b=kind=="AND" ? c.Gate("NOT",a) : c.Gate(kind,c.Input(),a);
                        c.Wire(b,new PinAddress(a.PinOwnerID,gate.InputPins[1].ID));
                        c.Output(a);
                        c.Output(b);
                    }
                    var desc=c.Description("feedback program "+kind+n);
                    var expected=new ulong[811];
                    foreach(string mode in new[]{"plain","previous","bound"})
                    {
                        bool compile=mode!="plain";
                        EventPlan.BoundFeedback=mode=="bound";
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
                            if(kind=="AND" && t%13==0) Simulator.RestoreViews();
                            ulong digest=Simulator.Plan.ActiveDigest(Digest(root,31)^Simulator.Pcg);
                            if(!compile) expected[t]=digest;
                            else Check(expected[t]==digest,$"feedback {n} tick {t}");
                        }
                        var p=Simulator.Plan;
                        states.WriteLine($"{kind},{n},{mode},{expected.Length},{p.BoundSteps},{expected[^1]:x16}");
                        if(mode!="previous")
                            log.WriteLine($"{n},{compile},{expected.Length},{p.TransitionCalls},{p.TransitionSteps},{Digest(root,31)^Simulator.Pcg:x16},{kind}");
                        Check((p.BoundSteps>0)==EventPlan.BoundFeedback,"missing bound path "+kind+n);
                        Check((p.TransitionSteps>0)==compile,"feedback coverage "+kind+n);
                    }
                }
            }
            finally
            {
                EventPlan.FeedbackPrograms=before;
                EventPlan.BoundFeedback=bound;
                EventPlan.FeedbackTables=previousTables;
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

        static void VerifyResolverSlots145()
        {
            using var log=new StreamWriter(folder+"/resolver-slots145.csv"){ AutoFlush=true };
            log.WriteLine("conflicts,indexed,local,tick,edits,writes,replacements,edit_us,pcg,hash");
            var model=Simulator.Model;
            bool local=EventPlan.LocalEnabled,sparse=EventPlan.SparseBuses;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=3;
                int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
                foreach(int n in new[]{0,64,1024})
                {
                    var c=new Circuit();
                    // Put the edited pins last to catch scans of root.InputPins.
                    var bank=new (PinAddress a,PinAddress b)[n];
                    for(int i=0;i<n;i++) bank[i]=(c.Input(),c.Input());
                    var a=c.Input();
                    var b=c.Input();
                    var x=c.Input();
                    var clock=c.Gate("CLOCK");
                    var reader=c.Gate("BUS-1",a);
                    var target=new PinAddress(reader.PinOwnerID,port);
                    c.Wire(b,target);
                    var gate=c.Gate("NAND",reader,clock);
                    var stage=new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[0].ID);
                    c.Output(gate);
                    // Initially compiled conflict, followed by unrelated
                    // active buses. The last output depends on every PCG shift.
                    for(int i=0;i<n;i++)
                    {
                        var bus=c.Gate("BUS-1",bank[i].a);
                        c.Wire(bank[i].b,new PinAddress(bus.PinOwnerID,port));
                    }
                    var last=c.Gate("BUS-1",a);
                    c.Wire(b,new PinAddress(last.PinOwnerID,port));
                    c.Output(last);
                    var desc=c.Description("snapshot resolver reuse");
                    var expected=new ulong[129];
                    var audio=new SimAudio();
                    foreach(bool indexed in new[]{false,true})
                    foreach(bool enabled in new[]{false,true})
                    {
                        Func<bool> retained=null;
                        Simulator.Reset(831);
                        EventPlan.SparseBuses=indexed;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(desc,library);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            int edits=0;
                            void Wire(PinAddress from,PinAddress to,bool add)
                            {
                                if(add) Simulator.AddConnection(root,from,to);
                                else Simulator.RemoveConnection(root,from,to);
                                edits++;
                            }
                            switch(t%8)
                            {
                                case 1: Wire(b,target,false); break;
                                case 2: Wire(b,target,true); break;
                                case 3: Wire(x,target,true); break;
                                case 4: Wire(x,target,false); break;
                                case 5:
                                    // Remove a still queued resolver, then reuse the pin.
                                    Wire(b,target,false);
                                    Wire(x,target,true);
                                    Wire(x,target,false);
                                    Wire(b,target,true);
                                    break;
                                case 6:
                                    Wire(x,stage,true);
                                    Wire(x,stage,false);
                                    Wire(b,stage,true);
                                    break;
                                case 7: Wire(b,stage,false); break;
                            }
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                            for(int i=0;i<root.InputPins.Length;i++) root.InputPins[i].State=(uint)((i+t)&1);
                            root.InputPins[2*n+2].State=t%3==0 ? 0xffff0000u : (uint)(t/3&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            var plan=Simulator.Plan;
                            ulong hash=Digest(root,Simulator.Pcg);
                            if(!indexed && !enabled) expected[t]=hash;
                            else Check(hash==expected[t],$"resolver reuse {n}/{indexed}/{enabled}/{t}");
                            if(enabled) retained??=plan.CaptureSchedule();
                            bool replaced=enabled && !retained();
                            if(enabled && t>0)
                            {
                                Check(plan==prior && plan.SeparateResolvers && !replaced,
                                    "resolver replaced the main schedule");
                                if(edits>0) Check(plan.LastChoiceWrites>0 && plan.LastChoiceWrites<=14,
                                    "nonlocal draw update");
                            }
                            log.WriteLine($"{n},{indexed},{enabled},{t},{edits},{plan.LastChoiceWrites},{(replaced ? 1 : 0)},{us:F2},{Simulator.Pcg},{hash:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.stepsPerClockTransition=period;
                EventPlan.LocalEnabled=local;
                EventPlan.SparseBuses=sparse;
            }
        }

        static void VerifyDriverEdits145()
        {
            using var log=new StreamWriter(folder+"/drivers145.csv"){AutoFlush=true};
            log.WriteLine("padding,indexed,local,tick,delta,adds,updates,removes,edit_us,bytes,pcg,hash");
            bool sparse=EventPlan.SparseBuses,local=EventPlan.LocalEnabled;
            var previous=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=5;
                foreach(int padding in new[]{0,63,129,4096})
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input();
                    var clock=c.Gate("CLOCK");
                    var reader=c.Gate("BUS-1",y);
                    var input=new PinAddress(reader.PinOwnerID,library.GetChipDescription("BUS-1").InputPins[0].ID);
                    var gate=c.Gate("NAND",clock,reader);
                    var stage=new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[0].ID);
                    for(int i=0;i<padding;i++) c.Gate("BUS-1");
                    var late=c.Gate("BUS-1",c.Gate("BUS-1",x));
                    var outPin=c.Output(reader);
                    var fixedNet=c.Output(gate);
                    c.Wire(y,fixedNet);
                    var desc=c.Description("snapshot driver edits");
                    var audio=new SimAudio();
                    var expected=new ulong[193];
                    foreach(bool indexed in new[]{false,true})
                    foreach(bool enabled in new[]{false,true})
                    {
                        Func<bool> retained=null;
                        Simulator.Reset(941);
                        EventPlan.SparseBuses=indexed;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(desc,library);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            int delta=0;
                            void Wire(PinAddress source,PinAddress target,bool add)
                            {
                                if(add) Simulator.AddConnection(root,source,target);
                                else Simulator.RemoveConnection(root,source,target);
                                delta++;
                            }
                            switch(t%16)
                            {
                                case 2: Wire(late,input,true); break;
                                case 3: Wire(x,input,true); break;
                                case 4: Wire(x,input,true); break;
                                case 5: Wire(x,stage,true); Wire(clock,outPin,true); break;
                                case 7: Wire(x,input,false); break;
                                case 8: Wire(late,input,false); break;
                                case 10: Wire(x,stage,false); Wire(clock,outPin,false); break;
                                case 12: Wire(x,input,false); break;
                            }
                            long bytes=GC.GetAllocatedBytesForCurrentThread();
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                            bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
                            root.InputPins[0].State=t%7==0 ? 0xffff0000u : (uint)(t&1);
                            root.InputPins[1].State=(uint)(t/3&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            var plan=Simulator.Plan;
                            ulong hash=Digest(root,Simulator.Pcg);
                            if(!indexed && !enabled) expected[t]=hash;
                            else Check(hash==expected[t],$"snapshot driver mismatch {padding}/{indexed}/{enabled}/{t}");
                            if(enabled) retained??=plan.CaptureSchedule();
                            if(enabled && t>=2) Check(prior==plan && retained(),"snapshot driver rebuilt");
                            if(enabled && t==192) Check(plan.ResolverAdds==36 && plan.ResolverUpdates==48 &&
                                plan.ResolverRemoves==36,"snapshot resolver edit counts");
                            log.WriteLine($"{padding},{indexed},{enabled},{t},{delta},{plan.ResolverAdds},{plan.ResolverUpdates},{plan.ResolverRemoves},{us:F2},{bytes},{Simulator.Pcg},{hash:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.SparseBuses=sparse;
                EventPlan.LocalEnabled=local;
                Simulator.Model=previous;
                Simulator.stepsPerClockTransition=period;
            }
        }

        static void VerifyRouteConflict145()
        {
            using var log=new StreamWriter(folder+"/rerank-conflict145.csv"){AutoFlush=true};
            log.WriteLine("indexed,local,tick,reorders,resolvers,pcg,hash");
            bool sparse=EventPlan.SparseBuses,local=EventPlan.LocalEnabled;
            var previous=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                var c=new Circuit();
                var x=c.Input();
                var y=c.Input();
                var clock=c.Gate("CLOCK");
                int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
                PinAddress In(PinAddress output) => new PinAddress(output.PinOwnerID,port);
                var reader=c.Gate("BUS-1");
                var early=c.Gate("BUS-1",reader);
                c.Wire(y,In(early));
                for(int i=0;i<70;i++) c.Gate("BUS-1");
                var writer=c.Gate("BUS-1",x);
                c.Wire(clock,In(writer));
                for(int i=0;i<5;i++) writer=c.Gate("BUS-1",writer);
                c.Output(c.Gate("NAND",early,clock));
                c.Output(early);
                var desc=c.Description("rerank two resolvers");
                var audio=new SimAudio();
                var expected=new ulong[257];
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=5;
                foreach(bool indexed in new[]{false,true})
                foreach(bool enabled in new[]{false,true})
                {
                    Simulator.Reset(912);
                    EventPlan.SparseBuses=indexed;
                    EventPlan.LocalEnabled=enabled;
                    var root=Simulator.BuildSimChip(desc,library);
                    for(int t=0;t<expected.Length;t++)
                    {
                        var prior=Simulator.Plan;
                        if(t%16==3) Simulator.AddConnection(root,writer,In(reader));
                        if(t%16==11) Simulator.RemoveConnection(root,writer,In(reader));
                        Simulator.ApplyModifications();
                        root.InputPins[0].State=t%9==0 ? 0xffff0000u : (uint)(t&1);
                        root.InputPins[1].State=(uint)(t/3&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        var plan=Simulator.Plan;
                        ulong hash=Digest(root,Simulator.Pcg);
                        if(!indexed && !enabled) expected[t]=hash;
                        else Check(hash==expected[t],$"resolver rank mismatch {indexed}/{enabled}/{t}");
                        if(enabled && t>=3)
                            Check(plan==prior && plan.RouteReorders==1 && plan.ResolverMoves>0,"resolver not moved locally");
                        log.WriteLine($"{indexed},{enabled},{t},{plan.RouteReorders},{plan.ResolverMoves},{Simulator.Pcg},{hash:x16}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.SparseBuses=sparse;
                EventPlan.LocalEnabled=local;
                Simulator.Model=previous;
                Simulator.stepsPerClockTransition=period;
            }
        }

        static void VerifyRouteOrder145()
        {
            using var log=new StreamWriter(folder+"/rerank145.csv"){AutoFlush=true};
            log.WriteLine("padding,local,tick,reorders,last_ranks,visits,edit_us,hash");
            var previous=Simulator.Model;
            bool local=EventPlan.LocalEnabled;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=7;
                var audio=new SimAudio();
                int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
                foreach(int n in new[]{0,63,129,4096})
                {
                    var c=new Circuit();
                    var input=c.Input();
                    var a=c.Gate("BUS-1");
                    var b=c.Gate("BUS-1");
                    for(int i=0;i<n;i++) c.Gate("BUS-1");
                    var d=c.Gate("BUS-1");
                    var e=c.Gate("BUS-1");
                    var timer=c.Gate("CLOCK");
                    c.Output(c.Gate("NAND",a,timer));
                    c.Output(c.Gate("NAND",e,timer));
                    var desc=c.Description("sparse route order");
                    var expected=new ulong[81];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(781);
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(desc,library);
                        PinAddress[] chain={a,b,d,e};
                        void Connect(bool add)
                        {
                            for(int i=0;i<chain.Length;i++)
                            {
                                var from=i==0 ? input : chain[i-1];
                                var to=new PinAddress(chain[i].PinOwnerID,port);
                                if(add) Simulator.AddConnection(root,from,to);
                                else Simulator.RemoveConnection(root,from,to);
                            }
                        }
                        for(int tick=0;tick<expected.Length;tick++)
                        {
                            var old=Simulator.Plan;
                            bool edit=tick%5==2;
                            if(edit)
                            {
                                if(tick>2) Connect(false);
                                Array.Reverse(chain);
                                Connect(true);
                            }
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                            root.InputPins[0].State=tick%7==3 ? 0xffff0000u : (uint)(tick&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            ulong hash=Digest(root,Simulator.Pcg);
                            if(!enabled) expected[tick]=hash;
                            else Check(hash==expected[tick] && (tick==0 || old==Simulator.Plan),
                                $"local route order n={n} tick={tick}");
                            if(!edit) continue;
                            var p=Simulator.Plan;
                            if(enabled)
                            {
                                Check(p.LastRouteRanks==4 && p.LastRouteVisits==4 && p.RouteReorders==3*(tick/5+1),
                                    $"wrong route boundary {p.LastRouteRanks}/{p.LastRouteVisits}/{p.RouteReorders}");
                                for(int i=1;i<chain.Length;i++) Check(
                                    root.GetSubChipFromID(chain[i-1].PinOwnerID).Entry<
                                    root.GetSubChipFromID(chain[i].PinOwnerID).Entry,"backward route");
                            }
                            log.WriteLine($"{n},{enabled},{tick},{p.RouteReorders},{p.LastRouteRanks},{p.LastRouteVisits},{us:F2},{hash:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.stepsPerClockTransition=period;
                Simulator.Model=previous;
                EventPlan.LocalEnabled=local;
            }
        }

        static void VerifySectionConflicts145()
        {
            using var log=new StreamWriter(folder+"/section-conflicts145.csv"){AutoFlush=true};
            log.WriteLine("indexed,local,tick,added,removed,ops,pcg,hash");
            var model=Simulator.Model;
            bool local=EventPlan.LocalEnabled,index=EventPlan.SparseBuses,tables=Simulator.UseTables;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=5;
                Simulator.UseTables=false;
                int port=library.GetChipDescription("BUS-1").InputPins[0].ID;
                var inner=new Circuit();
                var x=inner.Input();
                var y=inner.Input();
                var clk=inner.Gate("CLOCK");
                var bus=inner.Gate("BUS-1",x);
                inner.Wire(y,new PinAddress(bus.PinOwnerID,port));
                var gate=inner.Gate("NAND",bus,clk);
                inner.Wire(x,new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID));
                var exit=inner.Output(gate);
                inner.Wire(bus,exit);
                var sub=inner.Description("three section conflicts");
                var lib=library.Snapshot(sub);
                var outer=new Circuit();
                var a=outer.Input();
                var b=outer.Input();
                var keep=outer.Gate("BUS-1",a);
                outer.Wire(b,new PinAddress(keep.PinOwnerID,port));
                outer.Output(keep);
                var consumer=outer.Gate("BUS-1");
                outer.Output(consumer);
                var target=new PinAddress(consumer.PinOwnerID,port);
                var desc=outer.Description("section conflicts host");
                var audio=new SimAudio();
                var expected=new ulong[97];
                foreach(bool indexed in new[]{false,true})
                foreach(bool enabled in new[]{false,true})
                {
                    Simulator.Reset(3049);
                    EventPlan.SparseBuses=indexed;
                    EventPlan.LocalEnabled=enabled;
                    var root=Simulator.BuildSimChip(desc,lib);
                    Func<bool> retained=null;
                    void Edit(int id,bool add,bool connect)
                    {
                        var first=new PinAddress(id,sub.InputPins[0].ID);
                        var second=new PinAddress(id,sub.InputPins[1].ID);
                        var result=new PinAddress(id,sub.OutputPins[0].ID);
                        if(add)
                        {
                            Simulator.AddSubChip(root,sub,lib,id,null);
                            Simulator.AddConnection(root,a,first);
                            Simulator.AddConnection(root,b,second);
                            if(connect) Simulator.AddConnection(root,result,target);
                        }
                        else
                        {
                            if(connect) Simulator.RemoveConnection(root,result,target);
                            Simulator.RemoveConnection(root,b,second);
                            Simulator.RemoveConnection(root,a,first);
                            Simulator.RemoveSubChip(root,id);
                        }
                    }
                    for(int t=0;t<expected.Length;t++)
                    {
                        switch(t%16)
                        {
                            case 1: Edit(501,true,true); break;
                            case 2: Edit(502,true,false); break;
                            case 5: Edit(501,false,true); break;
                            case 7: Edit(501,true,true); break;
                            case 9: Edit(503,true,false); Edit(503,false,false); break;
                            case 12: Edit(502,false,false); break;
                            case 14: Edit(501,false,true); break;
                        }
                        Simulator.ApplyModifications();
                        root.InputPins[0].State=t%7==0 ? 0xffff0000u : (uint)(t&1);
                        root.InputPins[1].State=(uint)(t/3&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        var plan=Simulator.Plan;
                        ulong hash=Digest(root,Simulator.Pcg);
                        if(!enabled && !indexed) expected[t]=hash;
                        else Check(hash==expected[t],$"section conflicts {indexed}/{enabled}/{t}");
                        if(enabled)
                        {
                            retained??=plan.CaptureSchedule();
                            Check(retained(),"section with conflicts rebuilt");
                            if(t==96) Check(plan.SectionsAdded==24 && plan.SectionsRemoved==24,
                                "section conflict counts");
                        }
                        log.WriteLine($"{indexed},{enabled},{t},{plan.SectionsAdded},{plan.SectionsRemoved},{plan.Count},{Simulator.Pcg},{hash:x16}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.stepsPerClockTransition=period;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
                EventPlan.SparseBuses=index;
            }
        }

        static void VerifySnapshotPages145()
        {
            using var log=new StreamWriter(folder+"/pages145.csv"){AutoFlush=true};
            log.WriteLine("local,tick,ops,added,removed,capacity,generation,pcg,hash");
            using(var queue=new Tree64(new Tree64Layout(65)))
            using(var timers=new Calendar(65))
            {
                var generations=new uint[65];
                generations[64]=4;
                timers.Schedule(64,97,4);
                generations[64]++;
                timers.Wake(97,queue,null,generations);
                Check(queue.Empty,"stale timer woke replacement");
                timers.Schedule(64,101,4);
                timers.Schedule(64,101,5);
                timers.Wake(101,queue,null,generations);
                Check(queue.FirstRank()==64,"replacement deadline was lost");
            }
            bool local=EventPlan.LocalEnabled,tables=Simulator.UseTables;
            var model=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                Simulator.stepsPerClockTransition=7;
                Simulator.UseTables=false;
                var c=new Circuit();
                var a=c.Input();
                var b=c.Input();
                var spare=c.Gate("BUS-1");
                var reader=c.Gate("BUS-1");
                c.Output(reader);
                var desc=c.Description("snapshot pages");
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                var bus=library.GetChipDescription("BUS-1");
                var target=new PinAddress(reader.PinOwnerID,bus.InputPins[0].ID);
                var wireIn=new PinAddress(801,bus.InputPins[0].ID);
                var wireOut=new PinAddress(801,bus.OutputPins[0].ID);
                var stage=new PinAddress(802,nand.InputPins[0].ID);
                var clkOut=new PinAddress(800,clock.OutputPins[0].ID);
                var audio=new SimAudio();
                var expected=new ulong[81];
                foreach(bool enabled in new[]{false,true})
                {
                    Simulator.Reset(4001);
                    EventPlan.LocalEnabled=enabled;
                    var root=Simulator.BuildSimChip(desc,library);
                    Func<bool> retained=null;
                    for(int t=0;t<expected.Length;t++)
                    {
                        switch(t)
                        {
                            case 1:
                                Simulator.RemoveSubChip(root,spare.PinOwnerID);
                                Simulator.AddSubChip(root,clock,library,800,null);
                                Simulator.AddSubChip(root,bus,library,801,null);
                                Simulator.AddSubChip(root,nand,library,802,null);
                                Simulator.AddConnection(root,a,wireIn);
                                Simulator.AddConnection(root,wireOut,target);
                                Simulator.AddConnection(root,clkOut,stage);
                                Simulator.AddConnection(root,b,stage);
                                break;
                            case 3:
                                Simulator.AddConnection(root,b,wireIn);
                                for(int i=0;i<64;i++) Simulator.AddSubChip(root,clock,library,900+i,null);
                                break;
                            case 5:
                                for(int i=64;i<130;i++) Simulator.AddSubChip(root,clock,library,900+i,null);
                                break;
                            case 9:
                                Simulator.RemoveConnection(root,b,wireIn);
                                Simulator.RemoveConnection(root,b,stage);
                                Simulator.RemoveConnection(root,clkOut,stage);
                                Simulator.RemoveSubChip(root,800);
                                Simulator.AddSubChip(root,clock,library,800,null);
                                Simulator.AddConnection(root,clkOut,stage);
                                break;
                            case 16:
                                Simulator.RemoveConnection(root,wireOut,target);
                                Simulator.RemoveConnection(root,a,wireIn);
                                Simulator.RemoveSubChip(root,801);
                                Simulator.AddConnection(root,b,target);
                                break;
                            case 30:
                                for(int i=0;i<130;i++) Simulator.RemoveSubChip(root,900+i);
                                break;
                        }
                        Simulator.ApplyModifications();
                        root.InputPins[0].State=(uint)(t&1);
                        root.InputPins[1].State=(uint)(t/3&1);
                        if(enabled && t==34) Simulator.Plan.Refresh();
                        Simulator.RunSimulationStep(root,null,audio);
                        var plan=Simulator.Plan;
                        ulong hash=Digest(root,Simulator.Pcg);
                        if(!enabled) expected[t]=hash;
                        else
                        {
                            retained??=plan.CaptureSchedule();
                            Check(retained() && hash==expected[t],$"snapshot pages mismatch tick={t} hash={hash:x16}/{expected[t]:x16}");
                            if(t>=5) Check(plan.ExtraCapacity>=133,"snapshot growth missing");
                            if(t>=9) Check(plan.TimerGeneration(root.GetSubChipFromID(800))==2,"clock slot not reused");
                            if(t>=30) Check(plan.SectionsAdded==134 && plan.SectionsRemoved==133,"unexpected section counts");
                        }
                        log.WriteLine($"{enabled},{t},{plan.Count},{plan.SectionsAdded},{plan.SectionsRemoved},{plan.ExtraCapacity},{(enabled && t>0 ? plan.TimerGeneration(root.GetSubChipFromID(800)) : 0)},{Simulator.Pcg},{hash:x16}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.UseTables=tables;
                Simulator.stepsPerClockTransition=period;
                EventPlan.LocalEnabled=local;
            }
        }

        static ulong OrderMetadata(SimChip chip,ulong hash)
        {
            hash=(hash^(uint)chip.numInputsReady)*1099511628211UL;
            hash=(hash^(uint)chip.numConnectedInputs)*1099511628211UL;
            void Add(SimPin[] pins)
            {
                foreach(var p in pins)
                {
                    hash=(hash^(ulong)p.lastUpdatedFrameIndex)*1099511628211UL;
                    hash=(hash^(uint)p.numInputsReceivedThisFrame)*1099511628211UL;
                }
            }
            Add(chip.InputPins);
            Add(chip.OutputPins);
            foreach(var child in chip.SubChips) hash=OrderMetadata(child,hash);
            return hash;
        }

        static void VerifyWireBatches145()
        {
            Simulator.Native=Simulator.UseTables=true;
            var c=new Circuit();
            var data=c.Input();
            var enable=c.Input();
            var tri=c.Gate("3-STATE BUFFER",data);
            var target=new PinAddress(tri.PinOwnerID,library.GetChipDescription("3-STATE BUFFER").InputPins[1].ID);
            c.Output(tri);
            for(int i=0;i<65;i++) c.Output(c.Gate("NAND",data,enable));
            var desc=c.Description("ordered batch after materialization");
            var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[20];
            foreach(bool local in new[]{false,true})
            {
                Simulator.Reset(341);
                EventPlan.LocalEnabled=EventPlan.StableWires=local;
                var root=Simulator.BuildSimChip(desc,library);
                var audio=new SimAudio();
                for(int t=0;t<expected.Length;t++)
                {
                    long before=Simulator.OrderedChildren;
                    if(t>0)
                    {
                        if(t%2==1) Simulator.AddConnection(root,enable,target);
                        else Simulator.RemoveConnection(root,enable,target);
                    }
                    switch(t)
                    {
                        case 5: Simulator.AddPin(root,9001,false,1); break;
                        case 6: Simulator.RemovePin(root,9001); break;
                        case 9: Simulator.AddSubChip(root,library.GetChipDescription("NAND"),library,9002,null); break;
                        case 11: Simulator.RemoveSubChip(root,9002); break;
                    }
                    Simulator.ApplyModifications();
                    root.InputPins[0].State=t%3==0 ? 0xffff0000u : (uint)(t&1);
                    root.InputPins[1].State=(uint)(t/2&1);
                    Simulator.RunSimulationStep(root,null,audio);
                    if(local && t>1)
                        Check((Simulator.OrderedChildren!=before)==
                            (!EventPlan.StablePorts && (t is 5 or 6) || !EventPlan.StableSections && (t is 9 or 11)),"wire batch fallback "+t);
                    if(t>0)
                    {
                        int remaining=7;
                        while(remaining>0) remaining-=Simulator.RunBatch(root,null,audio,remaining);
                        if(EventPlan.MixedEnabled) Check(Simulator.Plan.Mixed?.Calls>0,"lost mixed batch "+t);
                    }
                    var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                    if(!local) expected[t]=state;
                    else Check(state==expected[t],"native wire batch "+t);
                }
            }
        }

        static void VerifyBranchWires145()
        {
            using var log=new StreamWriter(folder+"/branch-wires145.csv"){AutoFlush=true};
            log.WriteLine("diamonds,mode,tick,ordered,permutations,ops,visited,apply_us,total_us,draws,pcg,hash,metadata,late");
            var nand=library.GetChipDescription("NAND");
            PinAddress Second(PinAddress gate) => new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID);
            foreach(int n in new[]{1,16,33,129,384})
            {
                var c=new Circuit();
                var a=c.Input();
                var b=c.Input();
                var x=c.Input();
                PinAddress entry=default,left=default,right=default,join=default;
                for(int j=0;j<n;j++)
                {
                    var head=j==0 ? c.Gate("NAND",a) : c.Gate("NAND",a,join);
                    if(j==0) entry=Second(head);
                    left=c.Gate("NAND",head,b);
                    right=c.Gate("NAND",head,a);
                    join=c.Gate("NAND",left,right);
                    c.Output(join);
                }
                var target=Second(join);
                var desc=c.Description("branch and merge");
                var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[50];
                for(int mode=0;mode<3;mode++)
                {
                    Simulator.Reset(832);
                    EventPlan.LocalEnabled=mode!=0;
                    EventPlan.StableWires=true;
                    EventPlan.BranchWires=mode==2;
                    var root=Simulator.BuildSimChip(desc,library);
                    var audio=new SimAudio();
                    Func<bool> retained=null;
                    for(int t=0;t<expected.Length;t++)
                    {
                        var prior=Simulator.Plan;
                        long before=Simulator.OrderedChildren, passes=prior?.BranchPasses??0, ops=prior?.Executed??0;
                        if(t>=2 && t<34)
                        {
                            if(t%2==0) Simulator.AddConnection(root,x,entry);
                            else Simulator.RemoveConnection(root,x,entry);
                            // Two distinct inputs can depend on the same gate.
                            if(t%4==2)
                            {
                                Simulator.RemoveConnection(root,right,target);
                                Simulator.AddConnection(root,left,target);
                            }
                            if(t%4==0)
                            {
                                Simulator.RemoveConnection(root,left,target);
                                Simulator.AddConnection(root,right,target);
                            }
                        }
                        if(t==34) Simulator.AddConnection(root,join,entry);
                        if(t==35) Simulator.RemoveConnection(root,join,entry);
                        // Inputs delivered after their consumer ran in the
                        // previous pass affect readiness even after a split.
                        int late=t>=36 ? root.SubChips.Count(chip=>chip.numInputsReady!=0) : 0;
                        if(t>=36 && t<49)
                        {
                            if(t%2==0) Simulator.AddConnection(root,x,entry);
                            else Simulator.RemoveConnection(root,x,entry);
                        }
                        root.InputPins[0].State=t%5==0 ? 0xffff0000u : 1u;
                        root.InputPins[1].State=(uint)(t/3&1);
                        root.InputPins[2].State=(uint)(t/2&1);
                        long start=Stopwatch.GetTimestamp();
                        Simulator.ApplyModifications();
                        long applied=Stopwatch.GetTimestamp();
                        Simulator.RunSimulationStep(root,null,audio);
                        long end=Stopwatch.GetTimestamp();
                        var plan=Simulator.Plan;
                        var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                        long ordered=Simulator.OrderedChildren-before;
                        long permutations=plan.BranchPasses-(prior==plan ? passes : 0);
                        long executed=plan.Executed-(prior==plan ? ops : 0);
                        if(mode==0) expected[t]=state;
                        else Check(expected[t]==state,$"branch order {n}/{mode}/{t} expected {expected[t]} got {state}");
                        if(mode==2)
                        {
                            retained??=plan.CaptureSchedule();
                            if(t>=2 && t<34)
                            {
                                Check(retained() && ordered==0 && permutations==1,"lost branched schedule "+n+"/"+t);
                                Check(plan.Graph.Visited==0,"forward wire scanned graph");
                            }
                            if(t==34 || t==35) Check(ordered==4*n,"missed cycle fallback");
                            if(t==34) Check(plan.Graph.Changed==4*n,"cycle did not merge");
                            if(t==35) Check(plan.Graph.Changed==4*n,"cycle did not split");
                            if(t>=36 && t<49)
                                Check(ordered==(late==0 ? 0 : 4*n),$"post-cycle readiness {n}/{t}/{late}");
                        }
                        double us=1e6/Stopwatch.Frequency;
                        log.WriteLine($"{n},{mode},{t},{ordered},{permutations},{executed},{plan.Graph?.Visited??0},{(applied-start)*us:F2},{(end-start)*us:F2},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{late}");
                    }
                }
            }
        }

        static void VerifyChangingOrder145()
        {
            using var log=new StreamWriter(folder+"/changing-order145.csv"){AutoFlush=true};
            log.WriteLine("size,mode,tick,edges,edits,sparse,members,scans,draws,pcg,hash,metadata,recovered,copies,changed,total_us");
            int port=library.GetChipDescription("NAND").InputPins[1].ID;
            bool leaves=EventPlan.LocalLeaves,history=EventPlan.OrderHistory;
            bool keep=EventPlan.KeepOrderSlots,fuse=EventPlan.FuseOrderMoves;
            bool compact=EventPlan.CompactOrder;
            try
            {
                foreach(int n in new[]{64,65,129,257})
                {
                    var c=new Circuit();
                    var input=c.Input();
                    var pins=new Dictionary<int,PinAddress>();
                    for(int i=0;i<n;i++)
                    {
                        var gate=c.Gate("NAND",input);
                        pins.Add(gate.PinOwnerID,gate);
                        if(i%3==0) c.Output(gate);
                    }
                    var desc=c.Description("changing graph");
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[98];
                    PinAddress[] ranks=null;
                    for(int mode=0;mode<6;mode++)
                    {
                        Simulator.Reset(741);
                        EventPlan.CompactOrder=mode is 1 or 2;
                        EventPlan.KeepOrderSlots=EventPlan.FuseOrderMoves=mode!=4;
                        EventPlan.OrderHistory=mode!=3;
                        var random=new Random(512+n);
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.LocalLeaves=mode!=2;
                        EventPlan.SparseOrder=true;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        Func<bool> retained=null;
                        int[] incoming=new int[n];
                        var previous=new SimChip[n];
                        var visible=root.SubChips;
                        for(int t=0;t<expected.Length;t++)
                        {
                            Array.Copy(root.SubChips,previous,n);
                            long copies=Simulator.Plan?.OrderCopies??0;
                            long passes=Simulator.Plan?.SparsePermutations??0;
                            long recovered=Simulator.Plan?.RecoveredSlots??0;
                            long members=Simulator.Plan?.OrderMembers??0;
                            long scans=Simulator.Plan?.OrderScans??0;
                            int edits=0,count=0;
                            if(t>=2)
                            {
                                // Choose edges by the original physical order,
                                // even as the reference rebuilds and reorders.
                                count=((t-2)%8) switch
                                {
                                    0=>1, 1=>2, 2=>n/4, 3=>n/4+1,
                                    4=>n/4, 5=>1, 6=>random.Next(2,n/4), _=>0
                                };
                                var next=new int[n];
                                for(int j=0;j<count;)
                                {
                                    int dest=random.Next(1,n);
                                    if(next[dest]!=0) continue;
                                    next[dest]=1+random.Next(dest);
                                    j++;
                                }
                                for(int j=1;j<n;j++)
                                {
                                    if(incoming[j]==next[j]) continue;
                                    var target=new PinAddress(ranks[j].PinOwnerID,port);
                                    if(incoming[j]!=0)
                                    {
                                        Simulator.RemoveConnection(root,ranks[incoming[j]-1],target);
                                        edits++;
                                    }
                                    if(next[j]!=0)
                                    {
                                        Simulator.AddConnection(root,ranks[next[j]-1],target);
                                        edits++;
                                    }
                                }
                                incoming=next;
                            }
                            root.InputPins[0].State=t%7==0 ? 0xffff0000u : (uint)(t&1);
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            double us=(Stopwatch.GetTimestamp()-start)*(1e6/Stopwatch.Frequency);
                            var plan=Simulator.Plan;
                            copies=plan.OrderCopies-copies;
                            int changed=0;
                            for(int i=0;i<n;i++) if(previous[i]!=root.SubChips[i]) changed++;
                            ranks??=root.SubChips.OrderBy(chip=>chip.Entry).Select(chip=>pins[chip.ID]).ToArray();
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            passes=plan.SparsePermutations-passes;
                            recovered=plan.RecoveredSlots-recovered;
                            members=plan.OrderMembers-members;
                            scans=plan.OrderScans-scans;
                            if(mode==0) expected[t]=state;
                            else
                            {
                                retained??=plan.CaptureSchedule();
                                Check(retained() && expected[t]==state,$"changing order {n}/{mode}/{t}");
                                bool sparse=edits!=0 && count>0 && count<=n/4;
                                Check(passes==(sparse ? 1 : 0) && scans<=n,$"changing order switch {n}/{mode}/{t}");
                                if(sparse) Check(members<=n/2 && members<=4*count+8,"stale endpoints");
                                if(mode!=4 && t>=2 && (t-2)%8 is 3 or 4)
                                    Check(scans==0,"redundant reindex across dense transition");
                                if(mode is 1 or 2 && t>=2)
                                {
                                    Check(visible==root.SubChips && plan.CheckOrderSlots(),$"invalid slots {n}/{mode}/{t}");
                                    Check(copies==changed,$"public writes {n}/{mode}/{t}: {copies} != {changed}");
                                    Check(scans==(t==2 ? n : 0),$"unexpected scan {n}/{mode}/{t}");
                                }
                            }
                            log.WriteLine($"{n},{mode},{t},{count},{edits},{passes},{members},{scans},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{recovered},{copies},{changed},{us:F2}");
                        }
                    }
                }
            }
            finally
            {
                EventPlan.LocalLeaves=leaves;
                EventPlan.OrderHistory=history;
                EventPlan.KeepOrderSlots=keep;
                EventPlan.FuseOrderMoves=fuse;
                EventPlan.CompactOrder=compact;
            }
        }

        // Keep the sparse index alive through more than two complete rounds
        // of the public array. Every other edit drops all peer wires.
        static void VerifyOrderWrap145()
        {
            using var log=new StreamWriter(folder+"/order-wrap145.csv"){AutoFlush=true};
            log.WriteLine("size,mode,tick,scans,copies,changed,draws,pcg,hash,metadata");
            int port=library.GetChipDescription("NAND").InputPins[1].ID;
            bool compact=EventPlan.CompactOrder;
            bool history=EventPlan.OrderHistory,keep=EventPlan.KeepOrderSlots,fuse=EventPlan.FuseOrderMoves;
            try
            {
                EventPlan.OrderHistory=EventPlan.KeepOrderSlots=EventPlan.FuseOrderMoves=true;
                foreach(int n in new[]{64,65,129})
                {
                    var c=new Circuit();
                    var source=c.Input();
                    var gates=new Dictionary<int,PinAddress>();
                    for(int i=0;i<n;i++)
                    {
                        var gate=c.Gate("NAND",source);
                        gates.Add(gate.PinOwnerID,gate);
                        if(i%4==0) c.Output(gate);
                    }
                    var desc=c.Description("wrap order");
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[2*n+13];
                    PinAddress[] ranks=null;
                    for(int mode=0;mode<3;mode++)
                    {
                        Simulator.Reset(924);
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.CompactOrder=mode==2;
                        EventPlan.SparseOrder=EventPlan.StableWires=true;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        var visible=root.SubChips;
                        var previous=new SimChip[n];
                        var random=new Random(462+n);
                        PinAddress writer=default,reader=default;
                        for(int t=0;t<expected.Length;t++)
                        {
                            if(t>=2)
                            {
                                if((t&1)==0)
                                {
                                    int rank=random.Next(1,n);
                                    writer=ranks[random.Next(rank)];
                                    reader=new PinAddress(ranks[rank].PinOwnerID,port);
                                    Simulator.AddConnection(root,writer,reader);
                                }
                                else Simulator.RemoveConnection(root,writer,reader);
                            }
                            root.InputPins[0].State=t%5==0 ? 0xffff0000u : (uint)(t&1);
                            Array.Copy(root.SubChips,previous,n);
                            long scans=Simulator.Plan?.OrderScans??0,copies=Simulator.Plan?.OrderCopies??0;
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            var plan=Simulator.Plan;
                            ranks??=root.SubChips.OrderBy(chip=>chip.Entry).Select(chip=>gates[chip.ID]).ToArray();
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            scans=plan.OrderScans-scans;
                            copies=plan.OrderCopies-copies;
                            int changed=0;
                            for(int i=0;i<n;i++) if(previous[i]!=root.SubChips[i]) changed++;
                            if(mode==0) expected[t]=state;
                            else Check(state==expected[t],$"wrap order {n}/{mode}/{t}");
                            if(mode==2 && t>=2)
                            {
                                Check(visible==root.SubChips && plan.CheckOrderSlots(),$"wrap slots {n}/{t}");
                                Check(copies==changed && scans==(t==2 ? n : 0),$"wrap work {n}/{t}");
                            }
                            log.WriteLine($"{n},{mode},{t},{scans},{copies},{changed},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16}");
                        }
                    }
                }
            }
            finally
            {
                EventPlan.OrderHistory=history;
                EventPlan.KeepOrderSlots=keep;
                EventPlan.FuseOrderMoves=fuse;
                EventPlan.CompactOrder=compact;
            }
        }

        // Run in a fresh player for each ordering. The 63-child case
        // exercises the regular interpreter without invoking sparse dispatch.
        static void VerifyColdOrder145(int first)
        {
            Check(first is 64 or 4097,"cold order size");
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Native=Simulator.UseTables=false;
            EventPlan.StableWires=EventPlan.BranchWires=true;
            using var cold=new StreamWriter(folder+"/cold-order145.csv"){AutoFlush=true};
            cold.WriteLine("size,mode,tick,apply_us,index_us,permute_us,total_us,pcg,draws,hash,metadata,prime_us");
            EventPlan.MeasureOrder=true;
            try { VerifySparseOrder145(cold,first); }
            finally { EventPlan.MeasureOrder=false; Simulator.Reset(); }
        }

        static void VerifySparseOrder145(StreamWriter cold=null,int first=0)
        {
            using var log=new StreamWriter(folder+"/sparse-order145.csv"){AutoFlush=true};
            log.WriteLine("linked,size,mode,tick,sparse,members,choices,copies,scans,peer_stamps,ops,apply_us,total_us,draws,pcg,hash,metadata");
            int port=library.GetChipDescription("NAND").InputPins[1].ID;
            PinAddress Second(PinAddress gate) => new PinAddress(gate.PinOwnerID,port);
            int[] sizes=cold==null ? new[]{63,64,65,129,513,4097} : new[]{63,first,first==64 ? 4097 : 64,first};
            foreach(bool linked in cold==null ? new[]{false,true} : new[]{false})
            foreach(int n in sizes)
            {
                var c=new Circuit();
                var a=c.Input();
                var x=c.Input();
                var extra=new List<PinAddress>();
                void Pad(int until)
                {
                    while(extra.Count<until)
                    {
                        var gate=linked ? c.Gate("NAND",a) : c.Gate("NAND");
                        extra.Add(gate);
                        if(linked) c.Output(gate);
                    }
                }
                Pad(n/7);
                var head=c.Gate("NAND",a);
                Pad(n/3);
                var left=c.Gate("NAND",head,a);
                Pad(n/2);
                var right=c.Gate("NAND",head,a);
                Pad(n-4);
                var join=c.Gate("NAND",left,right);
                c.Output(join);
                var desc=c.Description("sparse order");
                var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[cold==null ? 44 : 6];
                for(int mode=0;mode<3;mode++)
                {
                    Simulator.Reset(735);
                    EventPlan.LocalEnabled=mode!=0;
                    EventPlan.SparseOrder=mode==2;
                    var root=Simulator.BuildSimChip(desc,library);
                    var audio=new SimAudio();
                    Func<bool> retained=null;
                    PinAddress[] pads=null;
                    for(int t=0;t<expected.Length;t++)
                    {
                        var old=Simulator.Plan;
                        if(cold!=null) EventPlan.IndexTicks=EventPlan.PermuteTicks=EventPlan.PrimeTicks=0;
                        long sparse=old?.SparsePermutations??0, members=old?.OrderMembers??0;
                        long choices=old?.OrderChoices??0, copies=old?.OrderCopies??0, scans=old?.OrderScans??0;
                        long stamps=old?.PeerStamps??0, ops=old?.Executed??0;
                        if(t>=2)
                        {
                            if(t%2==0) Simulator.AddConnection(root,x,Second(head));
                            else Simulator.RemoveConnection(root,x,Second(head));
                            if(t<34 && t%2==0)
                            {
                                bool duplicate=t%4==2;
                                Simulator.RemoveConnection(root,duplicate ? right : left,Second(join));
                                Simulator.AddConnection(root,duplicate ? left : right,Second(join));
                            }
                            if(t is 34 or 36) Simulator.AddConnection(root,pads[0],Second(pads[^1]));
                            if(t is 35 or 37) Simulator.RemoveConnection(root,pads[0],Second(pads[^1]));
                            if(n<=129 && (t==38 || t==39))
                            {
                                for(int j=1;j<pads.Length;j++)
                                {
                                    if(t==38) Simulator.AddConnection(root,pads[j-1],Second(pads[j]));
                                    else Simulator.RemoveConnection(root,pads[j-1],Second(pads[j]));
                                }
                            }
                        }
                        root.InputPins[0].State=t==42 ? 0xffff0000u : 1u;
                        root.InputPins[1].State=(uint)(t/2&1);
                        long start=Stopwatch.GetTimestamp();
                        Simulator.ApplyModifications();
                        long applied=Stopwatch.GetTimestamp();
                        Simulator.RunSimulationStep(root,null,audio);
                        long end=Stopwatch.GetTimestamp();
                        var plan=Simulator.Plan;
                        if(t==0) pads=extra.OrderBy(p=>root.GetSubChipFromID(p.PinOwnerID).Entry).ToArray();
                        var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                        if(mode==0) expected[t]=state;
                        else
                        {
                            Check(expected[t]==state,$"sparse order {linked}/{n}/{mode}/{t} expected {expected[t]} got {state}");
                            retained??=plan.CaptureSchedule();
                            Check(retained(),"sparse wire edit replaced schedule");
                        }
                        sparse=plan.SparsePermutations-sparse;
                        members=plan.OrderMembers-members;
                        choices=plan.OrderChoices-choices;
                        copies=plan.OrderCopies-copies;
                        scans=plan.OrderScans-scans;
                        stamps=plan.PeerStamps-stamps;
                        ops=plan.Executed-(old==plan ? ops : 0);
                        if(mode==2 && n>=64 && t>=2)
                        {
                            bool dense=n<=129 && t==38;
                            Check(sparse==(dense ? 0 : 1),$"sparse order crossover {n}/{t}");
                            if(t<34)
                            {
                                Check(members==4 && stamps==4 && choices<=18,"independent tail scanned");
                                Check(scans==(t==2 ? n : 0),"unexpected position refresh");
                            }
                            if(t>=34) Check(scans<=n,"multiple position scans per batch");
                        }
                        double us=1e6/Stopwatch.Frequency;
                        if(cold!=null) cold.WriteLine($"{n},{mode},{t},{(applied-start)*us:F2},{EventPlan.IndexTicks*us:F2},{EventPlan.PermuteTicks*us:F2},{(end-start)*us:F2},{Simulator.Pcg},{Simulator.rng.draws},{state.Item1:x16},{state.Item2:x16},{EventPlan.PrimeTicks*us:F2}");
                        log.WriteLine($"{linked},{n},{mode},{t},{sparse},{members},{choices},{copies},{scans},{stamps},{ops},{(applied-start)*us:F2},{(end-start)*us:F2},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16}");
                    }
                }
            }
        }

        static void VerifyRootPorts145()
        {
            using var log=new StreamWriter(folder+"/root-ports145.csv"){AutoFlush=true};
            log.WriteLine("size,mode,tick,inputs,outputs,samples,writes,metadata_ports,builds,ordered,apply_us,total_us,draws,pcg,hash,metadata,stable_ports");
            var nand=library.GetChipDescription("NAND");
            bool index=EventPlan.IndexPorts;
            try
            {
                foreach(int n in new[]{63,64,65,129,513,4097})
                {
                    var c=new Circuit();
                    var inputs=Enumerable.Range(0,n).Select(_=>c.Input()).ToArray();
                    var gate=c.Gate("NAND",inputs[0]);
                    var first=new PinAddress(gate.PinOwnerID,nand.InputPins[0].ID);
                    var second=new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID);
                    var outputs=inputs.Select(p=>c.Output(p)).ToArray();
                    var desc=c.Description("root ports");
                    // Start one case dense, then cross the compacting threshold
                    // in both directions without changing the public pin arrays.
                    int direct=n==65 ? 36 : n==129 ? 17 : 1;
                    Array.Resize(ref desc.Wires,1+direct);
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[56];
                    for(int mode=0;mode<3;mode++)
                    {
                        Simulator.Reset(184);
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.IndexPorts=mode==2;
                        EventPlan.StableWires=true;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        var reused=new PinAddress(20001,0);
                        Func<bool> retained=null;
                        for(int t=0;t<expected.Length;t++)
                        {
                            void Add(PinAddress a,PinAddress b)=>Simulator.AddConnection(root,a,b);
                            void Drop(PinAddress a,PinAddress b)=>Simulator.RemoveConnection(root,a,b);
                            if(t==2) Add(inputs[^1],second);
                            if(t==3)
                            {
                                Drop(inputs[^1],second);
                                for(int j=1;j<direct;j++) Drop(inputs[j],outputs[j]);
                            }
                            if(t>=4 && t<34)
                            {
                                if((t&1)==0)
                                {
                                    Add(inputs[^1],second);
                                    Add(inputs[^1],outputs[^1]);
                                    Add(gate,outputs[n/2]);
                                }
                                else
                                {
                                    Drop(inputs[^1],second);
                                    Drop(inputs[^1],outputs[^1]);
                                    Drop(gate,outputs[n/2]);
                                }
                            }
                            switch(t)
                            {
                                case 34: Drop(inputs[0],outputs[0]); Drop(inputs[0],first); break;
                                case 36: Add(inputs[^1],outputs[0]); break;
                                case 37: Drop(inputs[^1],outputs[0]); Add(inputs[1],outputs[0]); break;
                                case 38: Add(inputs[0],first); Add(gate,outputs[^1]); break;
                                case 39: Add(inputs[0],outputs[0]); break;
                                case 40: Drop(inputs[1],outputs[0]); break;
                                case 41: Drop(gate,outputs[^1]); break;
                                case 42:
                                    for(int j=1;j<36;j++) Add(inputs[j],outputs[j]);
                                    break;
                                case 43:
                                    for(int j=1;j<36;j++) Drop(inputs[j],outputs[j]);
                                    break;
                                case 44: Simulator.AddPin(root,20001,false,1); break;
                                case 45: Simulator.RemovePin(root,20001); break;
                                case 46: Add(inputs[^1],second); break;
                                case 48: Drop(inputs[^1],second); break;
                                case 50: Add(inputs[^1],outputs[^1]); break;
                                case 51: Drop(inputs[^1],outputs[^1]); break;
                                case 52: Simulator.AddPin(root,20001,true,1); break;
                                case 53: Add(reused,outputs[^1]); break;
                                case 54: Drop(reused,outputs[^1]); Simulator.RemovePin(root,20001); break;
                                case 55: Add(inputs[^1],outputs[^1]); break;
                            }
                            root.InputPins[0].State=t%3==0 ? 0xffff0000u : (uint)(t&1);
                            root.InputPins[1].State=root.InputPins[^1].State=t is 36 or 37 ? 1u : (uint)(t/2&1);
                            var old=Simulator.Plan;
                            long samples=old?.PortSamples??0,writes=old?.PortWrites??0;
                            long metadata=old?.PortMetadata??0,builds=old?.PortBuilds??0,ordered=Simulator.OrderedChildren;
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            long applied=Stopwatch.GetTimestamp();
                            Simulator.RunSimulationStep(root,null,audio);
                            if(t==49)
                            {
                                int remaining=7;
                                while(remaining>0) remaining-=Simulator.RunBatch(root,null,audio,remaining);
                            }
                            long end=Stopwatch.GetTimestamp();
                            var plan=Simulator.Plan;
                            samples=plan.PortSamples-(old==plan ? samples : 0);
                            writes=plan.PortWrites-(old==plan ? writes : 0);
                            metadata=plan.PortMetadata-(old==plan ? metadata : 0);
                            builds=plan.PortBuilds-(old==plan ? builds : 0);
                            ordered=Simulator.OrderedChildren-ordered;
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(mode==0) expected[t]=state;
                            else
                            {
                                Check(expected[t]==state,$"root ports {n}/{mode}/{t} expected {expected[t]} got {state}");
                                if(t>=44)
                                {
                                    var address=t==44 ? root.OutputPins[^1] : t is 52 or 53 ? root.InputPins[^1] : null;
                                    Check(root.IndexedPort(20001)==address && root.IndexedPort(inputs[0].PinOwnerID)==root.InputPins[0],
                                        $"root address index {n}/{mode}/{t}");
                                }
                                retained??=plan.CaptureSchedule();
                                if(t>=2 && t<39) Check(retained() && ordered==0,"ports replaced schedule");
                            }
                            int connected=root.InputPins.Count(p=>p.ConnectedTargetPins.Length>0);
                            int driven=root.OutputPins.Count(p=>p.numInputConnections>0);
                            if(mode==2 && n>=64 && t>=3 && (t<39 || t is 41 or 42 or 43 or 46 or 47 or 48 or 50 or 51))
                            {
                                Check(samples==connected && writes<=connected,$"port visit {n}/{t}");
                                Check(metadata==(t is 35 or 47 ? 0 : connected+driven),$"port stamp {n}/{t}");
                            }
                            double us=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{n},{mode},{t},{connected},{driven},{samples},{writes},{metadata},{builds},{ordered},{(applied-start)*us:F2},{(end-start)*us:F2},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{EventPlan.StablePorts}");
                        }
                    }
                }
            }
            finally { EventPlan.IndexPorts=index; }
        }

        static void VerifyDenseDelivery145()
        {
            using var log=new StreamWriter(folder+"/dense-delivery145.csv"){AutoFlush=true};
            using var paired=new StreamWriter(folder+"/dense-pairs145.csv");
            paired.WriteLine("round,variant,tick,draws,pcg,hash,metadata,total_us");
            log.WriteLine("size,mode,tick,ordered,passes,checks,dense,fixed_stamps,builds,ports,draws,pcg,hash,metadata,total_us");
            var nand=library.GetChipDescription("NAND");
            PinAddress In(PinAddress gate,int which=0)=>new PinAddress(gate.PinOwnerID,nand.InputPins[which].ID);
            bool inline=EventPlan.StampWires,ports=EventPlan.IndexPorts,collect=EventPlan.CollectFixedPeers;
            try
            {
                EventPlan.StableWires=EventPlan.BranchWires=EventPlan.IndexPorts=true;
                foreach(int n in new[]{8,63,64,129,513,1536})
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var x=c.Input();
                    var y=c.Input();
                    for(int i=3;i<64;i++) c.Input();
                    var gates=new PinAddress[n];
                    PinAddress output=default;
                    for(int i=0;i<n;i++)
                    {
                        gates[i]=c.Gate("NAND");
                        if(i%4==0 && i<n-2) c.Wire(a,In(gates[i]));
                        if(i!=0) c.Wire(gates[i-1],In(gates[i],1));
                        output=c.Output(gates[i]);
                    }
                    // The last writer supplies both inputs on one reader.
                    c.Wire(gates[^2],In(gates[^1]));
                    var direct=c.Output(x);
                    var desc=c.Description("dense delivery");
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[81];
                    for(int round=0;round<(n==1536 ? 6 : 1);round++)
                    foreach(int variant in round switch
                    {
                        0 => n==1536 ? new[]{0,1,2,3} : new[]{0,1,2},
                        1 => new[]{3,2,1}, 2 => new[]{2,3,1}, 3 => new[]{1,3,2},
                        4 => new[]{3,1,2}, _ => new[]{2,1,3}
                    })
                    {
                        int mode=variant==3 ? 2 : variant;
                        EventPlan.CollectFixedPeers=variant==2;
                        Simulator.Reset(418);
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.StampWires=mode==2;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        Func<bool> retained=null;
                        void Add(PinAddress from,PinAddress to)=>Simulator.AddConnection(root,from,to);
                        void Drop(PinAddress from,PinAddress to)=>Simulator.RemoveConnection(root,from,to);
                        for(int t=0;t<expected.Length;t++)
                        {
                            if(t>=2 && t<72)
                            {
                                if((t&1)==0) Add(x,In(gates[0],1));
                                else Drop(x,In(gates[0],1));
                            }
                            switch(t)
                            {
                                case 18: Drop(gates[n/2-1],In(gates[n/2],1)); break;
                                case 20: Drop(gates[^1],output); Add(x,output); break;
                                case 24: Drop(x,output); Add(gates[^1],output); break;
                                case 26: Drop(x,direct); Add(y,direct); break;
                                case 28: Drop(y,direct); Add(x,direct); break;
                                case 30: Drop(gates[^2],In(gates[^1])); Add(y,In(gates[^1])); break;
                                case 32: Drop(y,In(gates[^1])); Add(gates[^2],In(gates[^1])); break;
                                case 34: Drop(gates[^1],output); break;
                                case 36: Add(gates[^1],output); break;
                                case 50: Add(gates[n/2-1],In(gates[n/2],1)); break;
                                case 66:
                                    // Same edge count, different receiver in a still unique chain.
                                    Drop(gates[^2],In(gates[^1]));
                                    Add(gates[^3],In(gates[^2]));
                                    break;
                                case 68: Add(a,In(gates[^2])); break;
                                case 69: Drop(a,In(gates[^2])); break;
                                case 73:
                                    // A single ready head does not guarantee a unique order.
                                    Drop(gates[n/2-1],In(gates[n/2],1));
                                    Add(gates[n/2-2],In(gates[n/2],1));
                                    break;
                                case 74:
                                    Drop(gates[n/2-2],In(gates[n/2],1));
                                    Add(gates[n/2-1],In(gates[n/2],1));
                                    break;
                                case 75: case 78: Add(x,In(gates[0],1)); break;
                                case 76: case 79: Drop(x,In(gates[0],1)); break;
                                case 77: Drop(gates[^3],In(gates[^2])); break;
                            }
                            root.InputPins[0].State=t%13==0 ? 0xffff0000u : 1u;
                            root.InputPins[1].State=root.InputPins[2].State=(uint)(t/4&1);
                            var prior=Simulator.Plan;
                            long ordered=Simulator.OrderedChildren,passes=prior?.BranchPasses??0;
                            long checks=prior?.ChildInputChecks??0,dense=prior?.DenseStamps??0;
                            long fixedStamps=prior?.FixedStamps??0,builds=prior?.FixedBuilds??0;
                            long metadataPorts=prior?.PortMetadata??0;
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            double us=(Stopwatch.GetTimestamp()-start)*(1e6/Stopwatch.Frequency);
                            var plan=Simulator.Plan;
                            ordered=Simulator.OrderedChildren-ordered;
                            passes=plan.BranchPasses-passes;
                            checks=plan.ChildInputChecks-checks;
                            dense=plan.DenseStamps-dense;
                            fixedStamps=plan.FixedStamps-fixedStamps;
                            builds=plan.FixedBuilds-builds;
                            metadataPorts=plan.PortMetadata-metadataPorts;
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(mode==0) expected[t]=state;
                            else
                            {
                                Check(state==expected[t],$"dense delivery {n}/{mode}/{t} expected {expected[t]} got {state}");
                                retained??=plan.CaptureSchedule();
                                bool drivers=EventPlan.LocalDrivers && EventPlan.EventBuses &&
                                    EventPlan.SparseBuses && Simulator.FastConflicts;
                                if(t<68 || drivers) Check(retained(),"dense delivery replaced schedule");
                                bool fallback=!drivers && t is 68 or 69;
                                bool local=t>=2 && t<80 && !fallback && t!=72;
                                bool branch=t is >=18 and <=50 or 66 or 73 or 74 or 77;
                                Check(passes==(branch ? 1 : 0) && ordered==(t==0 || fallback ? n : 0),$"dense pass {n}/{mode}/{t}");
                                Check(checks==(mode==1 && local ? 2*n : 0),$"child input scan {n}/{mode}/{t}");
                                int edges=n-(t>=18 && t<50 ? 1 : 0)-(t is 30 or 31 or >=77 ? 1 : 0);
                                int exits=n-(t is >=20 and <24 or 34 or 35 ? 1 : 0);
                                Check(dense==(mode==2 && branch ? edges+exits : 0),$"dense stamps {n}/{mode}/{t}");
                                Check(fixedStamps==(mode==2 && local && !branch ? edges : 0),$"fixed stamps {n}/{mode}/{t}");
                                Check(builds==(mode==2 && (t is 2 or 50 or 66 or 74 or 78 || t==70 && !drivers) ? 1 : 0),$"fixed index {n}/{mode}/{t}");
                            }
                            if(round==0 && variant<3)
                                log.WriteLine($"{n},{mode},{t},{ordered},{passes},{checks},{dense},{fixedStamps},{builds},{metadataPorts},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{us:F2}");
                            if(n==1536 && variant!=0)
                                paired.WriteLine($"{round},{variant},{t},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{us:F2}");
                        }
                    }
                }
            }
            finally
            {
                EventPlan.StampWires=inline;
                EventPlan.CollectFixedPeers=collect;
                EventPlan.IndexPorts=ports;
            }
        }

        static void VerifyOrderedWires145()
        {
            using var log=new StreamWriter(folder+"/ordered-wires145.csv"){AutoFlush=true};
            log.WriteLine("case,size,mode,tick,ordered,indexed,executed,apply_us,total_us,draws,pcg,hash,metadata");
            var model=Simulator.Model;
            bool local=EventPlan.LocalEnabled,native=Simulator.Native,tables=Simulator.UseTables;
            bool index=EventPlan.IndexReady,wires=EventPlan.StableWires,branches=EventPlan.BranchWires;
            bool sparseOrder=EventPlan.SparseOrder;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                int port=library.GetChipDescription("NAND").InputPins[1].ID;
                EventPlan.BranchWires=true;
                VerifyWireBatches145();
                Simulator.Native=Simulator.UseTables=false;
                VerifyBranchWires145();
                VerifySparseOrder145();
                VerifyChangingOrder145();
                VerifyOrderWrap145();
                VerifyRootPorts145();
                VerifyDenseDelivery145();
                EventPlan.SparseOrder=sparseOrder;
                int busPort=library.GetChipDescription("BUS-1").InputPins[0].ID;
                foreach(string kind in new[]{"parallel","chain","cycles"})
                foreach(int n in kind=="parallel" ? new[]{1,65,513,4096} : new[]{129,513,1536})
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var x=c.Input();
                    var y=c.Input();
                    var gates=new PinAddress[n];
                    var outputs=new PinAddress[n];
                    for(int j=0;j<n;j++)
                    {
                        gates[j]=kind=="cycles" && j%3==0 ? c.Gate("BUS-1") : c.Gate("NAND",a);
                        outputs[j]=c.Output(gates[j]);
                    }
                    PinAddress In(int j) => new PinAddress(gates[j].PinOwnerID,kind=="cycles" && j%3==0 ? busPort : port);
                    if(kind=="chain")
                        for(int j=1;j<n;j++) c.Wire(gates[j],In(j-1));
                    if(kind=="cycles")
                        for(int j=0;j<n;j++) c.Wire(gates[j],In(j%3==2 ? j-2 : j+1));
                    var target=In(n-1);
                    var desc=c.Description("order "+kind);
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[kind=="parallel" ? 57 : kind=="chain" ? 22 : 18];
                    for(int mode=0;mode<3;mode++)
                    {
                        Simulator.Reset(763);
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.StableWires=EventPlan.IndexReady=mode==2;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        Func<bool> retained=null;
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            long before=Simulator.OrderedChildren, selected=prior?.IndexedSelections??0;
                            long executed=prior?.Executed??0;
                            if(t>=2 && t<50)
                            {
                                if(t%2==0) Simulator.AddConnection(root,x,target);
                                else Simulator.RemoveConnection(root,x,target);
                            }
                            if(kind=="chain")
                            {
                                if(t==18) Simulator.RemoveConnection(root,gates[n/2],In(n/2-1));
                                if(t==20) Simulator.AddConnection(root,gates[n/2],In(n/2-1));
                            }
                            switch(t)
                            {
                                case 50:
                                    Simulator.AddConnection(root,x,target);
                                    Simulator.RemoveConnection(root,x,target);
                                    Simulator.AddConnection(root,y,target);
                                    Simulator.RemoveConnection(root,gates[0],outputs[0]);
                                    Simulator.AddConnection(root,x,outputs[0]);
                                    break;
                                case 51:
                                    Simulator.RemoveConnection(root,x,outputs[0]);
                                    Simulator.AddConnection(root,gates[0],outputs[0]);
                                    Simulator.AddConnection(root,x,target);
                                    break;
                                case 52: Simulator.RemoveConnection(root,x,target); break;
                                case 53: Simulator.RemoveConnection(root,y,target); break;
                                case 54: if(n>1) Simulator.AddConnection(root,gates[0],target); break;
                                case 55: if(n>1) Simulator.RemoveConnection(root,gates[0],target); break;
                                case 56: Simulator.AddConnection(root,x,target); break;
                            }
                            root.InputPins[0].State=t==50 ? 0xffff0000u : t==53 ? 0u : 1u;
                            root.InputPins[1].State=root.InputPins[2].State=t%3==0 ? 0xffff0000u : (uint)(t/2&1);
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            long applied=Stopwatch.GetTimestamp();
                            Simulator.RunSimulationStep(root,null,audio);
                            long end=Stopwatch.GetTimestamp();
                            var plan=Simulator.Plan;
                            long ordered=Simulator.OrderedChildren-before;
                            long indexed=plan.IndexedSelections-(prior==plan ? selected : 0);
                            long ops=plan.Executed-(prior==plan ? executed : 0);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(mode==0) expected[t]=state;
                            else Check(expected[t]==state,$"order {kind}/{n}/{mode}/{t} expected {expected[t]} got {state}");
                            if(mode!=0 && t>0) Check(prior==plan,"wire edit discarded local plan");
                            if(mode==2 && kind=="parallel")
                            {
                                retained??=plan.CaptureSchedule();
                                if(t>=2 && t<=50) Check(retained() && ordered==0,$"schedule changed {n}/{t}");
                                if(t>=2 && t<50) Check(ops<=3,"unrelated gates executed");
                                if(t==51 || t==52)
                                    Check(ordered==(EventPlan.LocalDrivers && EventPlan.EventBuses && EventPlan.SparseBuses &&
                                        Simulator.FastConflicts ? 0 : n),"wrong conflict path");
                                if(t>=53) Check(ordered==0,"failed to recover "+n+"/"+t);
                                if(t==54 && n>1 && EventPlan.BitPrograms && EventPlan.LocalLeaves && EventPlan.LaneGroups)
                                    Check(plan.LimitedGroups>0,"new dependency crossed an active lane group");
                            }
                            if(mode==2 && kind=="chain")
                            {
                                retained??=plan.CaptureSchedule();
                                if(t>=2) Check(retained() && ordered==0,"chain lost its schedule");
                                if(t==20) Check(plan.Graph.Visited==0,"forward edge visited unrelated nodes");
                                if(t==21) Check(plan.BranchPasses==3,"fixed order not restored");
                            }
                            if(mode==2 && kind!="parallel" && t==0)
                                Check((indexed>0)==(n>=256),"readiness index threshold");
                            double us=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{kind},{n},{mode},{t},{ordered},{indexed},{ops},{(applied-start)*us:F2},{(end-start)*us:F2},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.IndexReady=index;
                EventPlan.StableWires=wires;
                EventPlan.BranchWires=branches;
                EventPlan.SparseOrder=sparseOrder;
                EventPlan.LocalEnabled=local;
            }
        }

        // Keep the same timed window in the pre-change and shipping test trees.
        static void PortBench145(int size)
        {
            const int id=987654;
            var c=new Circuit();
            var x=c.Input();
            c.Input();
            c.Output(c.Gate("NAND",x));
            for(int j=1;j<size;j++) c.Gate("NAND");
            var desc=c.Description("port latency");
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Native=Simulator.UseTables=false;
            Simulator.stepsPerClockTransition=4;
            double us=1e6/Stopwatch.Frequency;
            using var log=new StreamWriter(folder+"/ports145.csv");
            log.WriteLine("size,run,action,open_us,open_bytes,apply_us,step_us,total_us,batch_us,repeat_us,end_us,bytes,ordered,executed,batch_ops,mixed,hash,metadata,draws,pcg");
            for(int run=-3;run<31;run++)
            {
                Simulator.Reset(619);
                var audio=new SimAudio();
                long memory=GC.GetAllocatedBytesForCurrentThread();
                long opening=Stopwatch.GetTimestamp();
                var root=Simulator.BuildSimChip(desc,library);
                root.InputPins[0].State=root.InputPins[1].State=0;
                Simulator.Prepare(root);
                double open=(Stopwatch.GetTimestamp()-opening)*us;
                long allocated=AllocatedSince(memory);
                Simulator.RunSimulationStep(root,null,audio);
                Simulator.RunSimulationStep(root,null,audio);
                void Batch()
                {
                    int left=5;
                    while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                }
                foreach(string action in new[]{"add","remove","repeat-add","repeat-remove","control"})
                {
                    if(action.EndsWith("add")) Simulator.AddPin(root,id,false,1);
                    else if(action.EndsWith("remove")) Simulator.RemovePin(root,id);
                    var plan=Simulator.Plan;
                    long ordered=Simulator.OrderedChildren, executed=plan.Executed;
                    memory=GC.GetAllocatedBytesForCurrentThread();
                    long start=Stopwatch.GetTimestamp();
                    Simulator.ApplyModifications();
                    long applied=Stopwatch.GetTimestamp();
                    Simulator.RunSimulationStep(root,null,audio);
                    long step=Stopwatch.GetTimestamp();
                    long ops=plan.Executed;
                    Batch();
                    long batch=Stopwatch.GetTimestamp();
                    Batch();
                    long end=Stopwatch.GetTimestamp();
                    long bytes=AllocatedSince(memory);
                    Check(Simulator.Plan==plan && root.OutputPins.Length==(action.EndsWith("add") ? 2 : 1),"port benchmark layout");
                    if(run<0) continue;
                    log.WriteLine($"{size},{run},{action},{open:F2},{allocated},{(applied-start)*us:F2},{(step-applied)*us:F2},{(step-start)*us:F2},{(batch-step)*us:F2},{(end-batch)*us:F2},{(batch-start)*us:F2},{bytes},{Simulator.OrderedChildren-ordered},{ops-executed},{plan.Executed-ops},{plan.Mixed!=null},{Digest(root,1):x16},{OrderMetadata(root,1):x16},{Simulator.rng.draws},{Simulator.Pcg}");
                }
            }
            Simulator.Reset();
        }

        static void VerifyOrderedStorage145(int size=0)
        {
            using var log=new StreamWriter(folder+"/ordered-storage145.csv"){AutoFlush=true};
            log.WriteLine("size,local,tick,ops,capacity,growth,moved,added,removed,draws,pcg,hash,metadata,apply_us,total_us,mode,retained,ordered,executed,paged,step_us,passes,binds,reason");
            var model=Simulator.Model;
            bool stable=EventPlan.StableSections,wires=EventPlan.StableWires,branches=EventPlan.BranchWires;
            bool local=EventPlan.LocalEnabled,native=Simulator.Native,tables=Simulator.UseTables;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Native=Simulator.UseTables=false;
                EventPlan.StableWires=EventPlan.BranchWires=true;
                var nand=library.GetChipDescription("NAND");
                const int id=987654;
                foreach(int n in size==0 ? new[]{1,61,62,63,64,129,513,4097} : new[]{size})
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input();
                    var gate=c.Gate("NAND",x);
                    c.Output(gate);
                    for(int i=1;i<n;i++) c.Gate("NAND");
                    var target=new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID);
                    var desc=c.Description("ordered storage");
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[46];
                    for(int mode=0;mode<3;mode++)
                    {
                        Simulator.Reset(619);
                        bool enabled=mode!=0;
                        EventPlan.StableSections=mode==2;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        Func<bool> retained=null;
                        void Add(int key)=>Simulator.AddSubChip(root,nand,library,key,null);
                        void Drop(int key)=>Simulator.RemoveSubChip(root,key);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            long ordered=Simulator.OrderedChildren,executed=prior?.Executed??0;
                            long kept=prior?.RetainedSections??0;
                            long moved=prior?.OrderedMoves??0,growth=prior?.OrderedGrowth??0;
                            int passes=prior?.OrderPasses??0,binds=prior?.MixedBinds??0;
                            if(t>=2 && t<34)
                            {
                                switch((t-2)%4)
                                {
                                    case 0: Add(id); break;
                                    case 1: Simulator.AddConnection(root,y,target); break;
                                    case 2: Simulator.RemoveConnection(root,y,target); break;
                                    case 3: Drop(id); break;
                                }
                            }
                            switch(t)
                            {
                                case 34:
                                    Add(id); Add(id+1);
                                    Simulator.AddConnection(root,new PinAddress(id,nand.OutputPins[0].ID),
                                        new PinAddress(id+1,nand.InputPins[0].ID));
                                    break;
                                case 35:
                                    Simulator.RemoveConnection(root,new PinAddress(id,nand.OutputPins[0].ID),
                                        new PinAddress(id+1,nand.InputPins[0].ID));
                                    Drop(id); Drop(id+1);
                                    break;
                                case 36: Add(id); Drop(id); break;
                                case 37: for(int j=0;j<70;j++) Add(id+j); break;
                                case 38: for(int j=0;j<70;j++) Drop(id+j); break;
                                case 39: Simulator.AddConnection(root,y,target); break;
                                case 40: Simulator.AddConnection(root,x,target); break;
                                case 41: Simulator.RemoveConnection(root,y,target); break;
                                case 42: Simulator.RemoveConnection(root,x,target); break;
                                case 43: Simulator.AddPin(root,id,false,1); break;
                                case 44: Simulator.RemovePin(root,id); break;
                                case 45: prior.Refresh(); break;
                            }
                            root.InputPins[0].State=(uint)(t&1);
                            root.InputPins[1].State=t%3==0 ? 0xffff0000u : (uint)(t/2&1);
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            long applied=Stopwatch.GetTimestamp();
                            Simulator.RunSimulationStep(root,null,audio);
                            long end=Stopwatch.GetTimestamp();
                            var plan=Simulator.Plan;
                            kept=plan.RetainedSections-kept;
                            passes=plan.OrderPasses-(prior==plan ? passes : 0);
                            binds=plan.MixedBinds-(prior==plan ? binds : 0);
                            ordered=Simulator.OrderedChildren-ordered;
                            executed=plan.Executed-(prior==plan ? executed : 0);
                            moved=plan.OrderedMoves-moved;
                            growth=plan.OrderedGrowth-growth;
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            Check(plan.Count==root.SubChips.Length+2,"unused ordered slots became active");
                            if(!enabled) expected[t]=state;
                            else
                            {
                                Check(expected[t]==state && (t==0 || prior==plan),$"ordered storage {n}/{t}");
                                if(t==0) retained=plan.CaptureOrderedStorage();
                                Check(retained(),$"ordered buffer replaced or stale slot {n}/{t}");
                                if(t>=2 && t<34) Check((t==2 || growth==0) && moved<=2,$"ordered prefix copied {n}/{t}");
                                if(t==38) Check(growth==0 && moved<=140,"excessive batch moves");
                                if(t==45) Check(plan.SectionsAdded==81 && plan.SectionsRemoved==81,"missing ordered edits");
                                if(t==45) Check(ordered==0 && executed==n+2,"forced Refresh did not drain all ranks");
                                // Mode 1 explicitly forces a full pass on tick 38.
                                if(t>=(mode==1 ? 40 : 39) && t<=42 && EventPlan.LocalDrivers && EventPlan.EventBuses &&
                                   EventPlan.SparseBuses && Simulator.FastConflicts)
                                    Check(ordered==0 && executed<=3 && passes==0 && binds==0 && plan.CheckOrderSlots(),
                                        $"driver traversed neighbours {n}/{mode}/{t}: {plan.EditFallback}");
                                if(t is 43 or 44 && EventPlan.StablePorts)
                                    Check(ordered==0 && executed<=3 && passes==0 && binds==0 && plan.CheckOrderSlots(),
                                        $"port traversed neighbours {n}/{mode}/{t}: {plan.EditFallback}");
                                if(mode==2 && t>=2 && t<=38)
                                {
                                    Check(ordered==0 && plan.CheckOrderSlots(),$"unexpected section pass {n}/{t}");
                                    int inserted=t==37 ? 70 : t==34 ? 2 : t<34 && (t-2)%4==0 ? 1 : 0;
                                    Check(executed<=3+inserted,$"unrelated section executed {n}/{t}");
                                    if(t==38) Check(plan.RetainedSections==162,"lost stable section");
                                }
                            }
                            double us=1e6/Stopwatch.Frequency;
                            string reason=t==45 ? "Refresh" : !enabled ? "recompile" :
                                t is 43 or 44 ? plan.EditFallback??"interface" :
                                t is 40 or 41 ? plan.EditFallback??"local driver" : passes>0 ? "order" : "stable";
                            log.WriteLine($"{n},{enabled},{t},{plan.Count},{plan.OrderedCapacity},{growth},{moved},{plan.SectionsAdded},{plan.SectionsRemoved},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{(applied-start)*us:F2},{(end-start)*us:F2},{mode},{kept},{ordered},{executed},1,{(end-applied)*us:F2},{passes},{binds},{reason}");
                        }
                    }
                }
                if(size==0) VerifySectionMarks145();
            }
            finally
            {
                Simulator.Reset();
                EventPlan.StableSections=stable;
                EventPlan.StableWires=wires;
                EventPlan.BranchWires=branches;
                Simulator.Model=model;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
            }
        }

        static void VerifySectionMarks145()
        {
            var nand=library.GetChipDescription("NAND");
            var clock=library.GetChipDescription("CLOCK");
            const int id=987654;
            var receiver=new PinAddress(id+1,nand.InputPins[0].ID);
            foreach(int n in new[]{62,63,64,127,129,4097})
            {
                var c=new Circuit();
                var x=c.Input();
                var gate=c.Gate("NAND",x,x);
                c.Output(gate);
                var hole=c.Gate("NAND");
                for(int i=2;i<n;i++) c.Gate("NAND");
                var desc=c.Description("pending section marks");
                var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[15];
                foreach(bool local in new[]{false,true})
                {
                    Simulator.Reset(621);
                    EventPlan.LocalEnabled=local;
                    var root=Simulator.BuildSimChip(desc,library);
                    var audio=new SimAudio();
                    void Add(int key)=>Simulator.AddSubChip(root,nand,library,key,null);
                    void Drop(int key)=>Simulator.RemoveSubChip(root,key);
                    for(int t=0;t<expected.Length;t++)
                    {
                        var prior=Simulator.Plan;
                        long before=Simulator.OrderedChildren;
                        Func<bool> check=null;
                        if(local && t>=2 && t<=7) check=prior.ProbeSectionQueues(t%2==0);
                        switch(t)
                        {
                            case 2: Add(id); Add(id+1); break;
                            case 3: Drop(id); break;
                            case 4: Add(id); break;
                            case 5: Drop(hole.PinOwnerID); break;
                            case 6: Drop(id); break;
                            case 7: Add(id); Add(id+2); break;
                            case 8:
                                // The last operation depends on an earlier gate.
                                // Filling a hole with it could reverse that edge.
                                Simulator.AddConnection(root,gate,new PinAddress(id+2,nand.InputPins[0].ID));
                                Drop(id);
                                break;
                            case 9: Simulator.AddSubChip(root,clock,library,id,null); break;
                            case 10: Drop(id); break;
                            case 11: Simulator.AddConnection(root,x,receiver); break;
                            case 12: Simulator.RemoveConnection(root,x,receiver); Drop(id+1); break;
                            case 13: prior.Refresh(); break;
                        }
                        Simulator.ApplyModifications();
                        if(check!=null) Check(check(),$"queue owner changed {n}/{t}");
                        root.InputPins[0].State=(uint)(t&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                        if(!local) expected[t]=state;
                        else
                        {
                            Check(expected[t]==state && (t==0 || prior==Simulator.Plan),$"section marks {n}/{t}");
                            if(t>=2 && t<=10)
                                Check((Simulator.OrderedChildren>before)==(t==8 || t>8 && !EventPlan.StableTimers),
                                    $"section fallback {n}/{t}");
                        }
                    }
                }
            }
        }

        static void VerifyEditGroups145()
        {
            using var log=new StreamWriter(folder+"/groups145.csv"){AutoFlush=true};
            log.WriteLine("model,size,round,mode,tick,children,publications,array_bytes,draws,pcg,hash,metadata,apply_us,total_us");
            var model=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            bool local=EventPlan.LocalEnabled,grouped=Simulator.GroupEdits;
            bool native=Simulator.Native,tables=Simulator.UseTables;
            try
            {
                Simulator.Native=Simulator.UseTables=false;
                Simulator.stepsPerClockTransition=4;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                const int id=987650;
                foreach(var propagation in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int n in new[]{64,513,4097})
                {
                    var c=new Circuit();
                    c.Output(c.Gate("CLOCK"));
                    for(int i=1;i<n;i++) c.Gate("NAND");
                    var desc=c.Description("group changes");
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[16];
                    for(int round=0;round<4;round++)
                    foreach(int mode in round%2==0 ? new[]{0,1,2} : new[]{0,2,1})
                    {
                        Simulator.Reset(221);
                        Simulator.Model=propagation;
                        EventPlan.LocalEnabled=mode!=0;
                        Simulator.GroupEdits=mode==2;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            long revision=Simulator.Revision;
                            int published=root.ChildPublications;
                            if(t>=2 && t<12)
                            {
                                for(int j=0;j<70;j++)
                                {
                                    if(t%2==0) Simulator.AddSubChip(root,nand,library,id+j,null);
                                    else Simulator.RemoveSubChip(root,id+(j*31)%70);
                                }
                            }
                            if(t==12 || t==13)
                            {
                                if(t==13) Simulator.RemoveSubChip(root,id);
                                Simulator.AddSubChip(root,t==12 ? clock : nand,library,id,null);
                                Simulator.AddSubChip(root,nand,library,id+1,null);
                                Simulator.RemoveSubChip(root,id+1);
                            }
                            if(t==14) Simulator.RemoveSubChip(root,id);
                            long slots=root.PublishedChildSlots;
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            long applied=Stopwatch.GetTimestamp();
                            long allocated=(root.PublishedChildSlots-slots)*IntPtr.Size;
                            Simulator.RunSimulationStep(root,null,audio);
                            long end=Stopwatch.GetTimestamp();
                            published=root.ChildPublications-published;
                            Simulator.RestoreViews();
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(mode==0) expected[t]=state;
                            else Check(state==expected[t] && (t==0 || prior==Simulator.Plan),$"group {propagation}/{n}/{mode}/{t}");
                            bool edit=t>=2 && t<=14;
                            Check(Simulator.Revision==revision+(edit ? 1 : 0),"edit revision");
                            if(mode==2) Check(published==(edit ? 1 : 0),"multiple child publications");
                            if(t is 12 or 13)
                                Check(root.GetSubChipFromID(id).ChipType==(t==12 ? ChipType.Clock : ChipType.Nand) &&
                                    !root.TryGetSubChipFromID(id+1).success,"obsolete child in index");
                            double us=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{propagation},{n},{round},{mode},{t},{root.SubChips.Length},{published},{allocated},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{(applied-start)*us:F2},{(end-start)*us:F2}");
                        }
                    }
                }
                VerifyMixedWireUpdates145();
                if(EventPlan.RecoverSnapshotBatches) VerifyBatchRecovery145();
                VerifyMixedSections145();
                VerifyNestedBranches145();
                VerifyQueueGrowth145();
                VerifyParentIndex145();
                VerifyLiveDefinitions145();
                VerifyDefinitionGuards145();
                VerifyNestedLayout145();
                VerifyPausedHierarchy145();
                VerifyStagedCommands145();
                VerifyRollback145();
                VerifyBusReplacement145();
                VerifyCallbackReplacement145();
                VerifyNestedCallbacks145();
                VerifyCollapsedDefinition145();
                VerifyRootExpansion145();
                VerifyNestedTimers145();
                VerifyUndoGroups145();
                VerifyConnectedReplacement145();
                VerifyBackgroundEdits145();
                VerifyBackgroundDependencies145();
                VerifyLibraryDeletion145();
                VerifyDependencyRollback145();
                VerifyRootResolverEdits145();
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                Simulator.stepsPerClockTransition=period;
                EventPlan.LocalEnabled=local;
                Simulator.GroupEdits=grouped;
            }
        }

        static void VerifyParentIndex145()
        {
            var nand=library.GetChipDescription("NAND");
            var clk=library.GetChipDescription("CLOCK");
            ChipDescription Child(string name,bool change)
            {
                var c=new Circuit();
                var a=c.Input();
                var b=c.Input();
                c.Output(c.Gate("NAND",a,change ? a : b));
                return c.Description(name);
            }
            var leaf=Child("shared",false);
            var other=Child("independent",false);
            var mid=new Circuit().Description("middle");
            mid.SubChips=Enumerable.Range(1,1024).Select(i=>new SubChipDescription {ID=i,Name="shared"}).ToArray();
            var root=new Circuit().Description("host");
            root.SubChips=new[]{new SubChipDescription{ID=1,Name="middle"},new SubChipDescription{ID=2,Name="middle"},
                new SubChipDescription{ID=3,Name="independent"},new SubChipDescription{ID=4,Name="CLOCK"}};
            var lib=new ChipLibrary(new[]{leaf,mid,other,root},new[]{nand,clk});
            Check(lib.GetDirectParentChips("SHARED").Single()==mid &&
                  lib.GetChildIds(mid,"shared").SequenceEqual(Enumerable.Range(1,1024)) &&
                  lib.GetChildIds(root,"middle").SequenceEqual(new[]{1,2}),"reverse placements");
            var original=lib.Compiler.Compile(root);
            var live=DefinitionCompiler.Instantiate(original,-1,null);
            var independent=live.GetSubChipFromID(3);
            var retainedClock=live.GetSubChipFromID(4);
            var revised=Child("shared",true);
            lib.NotifyChipSaved(revised);
            var updated=lib.Compiler.Compile(root);
            Check(updated!=original && updated.Children[0]!=original.Children[0] &&
                  updated.Children[2]==original.Children[2],"invalidation escaped parent chain");
            var next=DefinitionCompiler.Instantiate(updated,-1,null,live);
            Check(next.GetSubChipFromID(3)==independent && next.GetSubChipFromID(4)==retainedClock,
                "unrelated child was replaced");
            for(int id=1;id<=2;id++)
                foreach(var child in next.GetSubChipFromID(id).SubChips)
                    Check(child.Template.Source==revised,"stale shared instance");
            var reorder=Child("shared",false);
            Array.Reverse(reorder.InputPins);
            Check(Project.ChangedPorts(leaf,reorder).Count==0,"reordered ports lost connections");
            reorder.InputPins[1].BitCount=PinBitCount.Bit4;
            var changed=Project.ChangedPorts(leaf,reorder);
            Check(changed.SetEquals(new[]{(leaf.InputPins[0].ID,false)}),"port change by ordinal");
            var dev=new DevChipInstance();
            var src=new SubChipInstance(other,new SubChipDescription{ID=7,Name=other.Name});
            var target=new SubChipInstance(leaf,new SubChipDescription{ID=8,Name=leaf.Name});
            var sibling=new SubChipInstance(other,new SubChipDescription{ID=9,Name=other.Name});
            void Wire(SubChipInstance dest,int index)
            {
                var from=new WireInstance.ConnectionInfo{pin=src.OutputPins[0]};
                var to=new WireInstance.ConnectionInfo{pin=dest.InputPins[index]};
                dev.AddWire(new WireInstance(from,to,new UnityEngine.Vector2[2],dev.Wires.Count),true);
            }
            Wire(target,0); Wire(target,1); Wire(sibling,0);
            Check(dev.RemoveIncompatibleWires(new HashSet<int>{8},changed,reorder) &&
                  dev.Wires.Count==2 && dev.Wires[0].TargetPin==target.InputPins[1] &&
                  dev.Wires[1].TargetPin==sibling.InputPins[0],"wrong instance disconnected");
            mid.SubChips=Array.Empty<SubChipDescription>();
            lib.NotifyChipSaved(mid);
            Check(lib.GetDirectParentChips("shared").Length==0,"retained obsolete placements");
            var renamed=Child("renamed",true);
            lib.NotifyChipRenamed(renamed,"shared");
            Check(!lib.HasChip("shared") && lib.GetDirectParentChips("NAND").Contains(renamed),"rename index");
            lib.RemoveChip("renamed");
            Check(lib.GetDirectParentChips("NAND").Single()==other,"removed parent still indexed");
        }

        // Rebuild the reference plan with the same surviving child order
        // as the live hierarchy. Ready-child tie breaking observes it.
        static void PreserveOrder(SimChip old,SimChip current)
        {
            if(old==current || current.SubChips.Length==0) return;
            var byId=current.SubChips.ToDictionary(s=>s.ID);
            var added=current.SubChips.Where(c=>!old.TryGetSubChipFromID(c.ID).success).ToArray();
            int pos=0;
            foreach(var child in old.SubChips)
                if(byId.TryGetValue(child.ID,out var next))
                {
                    current.SubChips[pos++]=next;
                    PreserveOrder(child,next);
                }
            foreach(var child in added) current.SubChips[pos++]=child;
            Check(pos==current.SubChips.Length,"definition reference order");
        }

        static void VerifyLiveDefinitions145()
        {
            using var log=new StreamWriter(folder+"/live-definitions145.csv"){AutoFlush=true};
            using var reverse=new StreamWriter(folder+"/live-reverse145.csv"){AutoFlush=true};
            const string header="model,size,local,tick,definitions,instances,edits,removed,draws,pcg,hash,metadata,apply_us,total_us";
            log.WriteLine(header);
            reverse.WriteLine(header);
            var project=Project.ActiveProject;
            bool pack=Simulator.Pack,relink=EventPlan.RelinkDefinitions;
            var nand=library.GetChipDescription("NAND");
            var clock=library.GetChipDescription("CLOCK");
            var memory=library.GetChipDescription("dev.RAM-8");
            ChipDescription Leaf(int version)
            {
                var c=new Circuit();
                var a=c.Gate("CLOCK");
                var b=c.Gate("CLOCK");
                var gate=c.Gate("NAND",a,version is 0 or 3 ? a : b);
                if(version==2) c.Wire(a,new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID));
                c.Output(gate);
                var leaf=c.Description("shared clock");
                if(version==3) leaf.SubChips=leaf.SubChips.Where(s=>s.ID!=b.PinOwnerID).ToArray();
                return leaf;
            }
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int size in new[]{1,65,1024})
                {
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[24];
                    foreach(bool reversed in new[]{false,true})
                    foreach(bool enabled in reversed ? new[]{true,false} : new[]{false,true})
                    {
                        var leaf=Leaf(0);
                        var bank=new Circuit();
                        var output=bank.Output(new PinAddress(2,leaf.OutputPins[0].ID));
                        var middle=bank.Description("clock bank");
                        middle.SubChips=Enumerable.Range(2,size).Select(id=>new SubChipDescription{ID=id,Name=leaf.Name}).ToArray();
                        var c=new Circuit();
                        var clk=c.Gate("CLOCK");
                        var ram=c.Gate("dev.RAM-8");
                        c.Output(clk);
                        c.Output(new PinAddress(50,output.PinOwnerID));
                        c.Output(new PinAddress(51,output.PinOwnerID));
                        var desc=c.Description("running host");
                        for(int i=0;i<desc.Wires.Length;i++) desc.Wires[i].Points=new UnityEngine.Vector2[2];
                        desc.SubChips=desc.SubChips.Concat(new[]{new SubChipDescription{ID=50,Name=middle.Name},
                            new SubChipDescription{ID=51,Name=middle.Name}}).ToArray();
                        var lib=new ChipLibrary(new[]{leaf,middle,desc},new[]{nand,clock,memory});
                        var host=new Project(new ProjectDescription{ProjectName="MainTest",DeterministicSeed=219},lib);
                        lib.CacheDirectory=null;
                        lib.InvalidatePlans();
                        Simulator.Model=model;
                        EventPlan.RelinkDefinitions=enabled;
                        var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(desc,lib);
                        Check(!failed,"live definition load");
                        dev.SetSimChip(Simulator.BuildSimChip(desc,lib));
                        host.SetNewActiveDevChip(dev);
                        var original=dev.SimChip;
                        var independent=original.GetSubChipFromID(clk.PinOwnerID);
                        var retained=original.GetSubChipFromID(ram.PinOwnerID);
                        var data=retained.InternalState;
                        var audio=new SimAudio();
                        Func<bool> schedule=null;
                        for(int t=0;t<expected.Length;t++)
                        {
                            bool edit=t is 3 or 7 or 11 or 15 or 19;
                            if(edit)
                            {
                                if(t==19)
                                {
                                    var cleared=bank.Description(middle.Name);
                                    cleared.Wires=Array.Empty<WireDescription>();
                                    lib.NotifyChipSaved(cleared);
                                    lib.RemoveChip(leaf.Name);
                                }
                                else if(t==3)
                                {
                                    leaf.Wires=Leaf(1).Wires;
                                    lib.NotifyChipSaved(leaf);
                                }
                                else lib.NotifyChipSaved(Leaf(t==15 ? 3 : t==11 ? 1 : 2));
                            }
                            var old=dev.SimChip;
                            var prior=Simulator.Plan;
                            long revision=Simulator.Revision;
                            long start=Stopwatch.GetTimestamp();
                            if(edit)
                            {
                                dev.RebuildSimulation();
                                if(!enabled) PreserveOrder(old,dev.SimChip);
                            }
                            long applied=Stopwatch.GetTimestamp();
                            var root=dev.SimChip;
                            Simulator.RunSimulationStep(root,null,audio);
                            long end=Stopwatch.GetTimestamp();
                            Simulator.RestoreViews();
                            var plan=Simulator.Plan;
                            schedule??=plan.CaptureSchedule(model==PropagationModel.Snapshot);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            Check(root.GetSubChipFromID(clk.PinOwnerID)==independent &&
                                  root.GetSubChipFromID(ram.PinOwnerID)==retained && data==retained.InternalState,
                                  "unrelated memory or clock replaced");
                            if(!enabled && !reversed) expected[t]=state;
                            else Check(state==expected[t],$"live definition state {model}/{size}/{t} {state} != {expected[t]}");
                            if(enabled)
                            {
                                Check(original==root && (t==0 || plan==prior) && schedule(),
                                    $"lost live plan {model}/{size}/{t}: {prior?.EditFallback}");
                                Check(Simulator.Revision==revision+(edit ? 1 : 0),"definition revision");
                                if(edit) Check(plan.RelinkedDefinitions==(t==19 ? 2 : 3) &&
                                    plan.RelinkedInstances==3+(t==19 ? 0 : 2*size) &&
                                    plan.RelinkedRemovals==(t>=15 ? 2*size : 0),"wrong live dependency set");
                            }
                            double us=1e6/Stopwatch.Frequency;
                            (reversed ? reverse : log).WriteLine($"{model},{size},{(enabled?1:0)},{t},{(edit?plan.RelinkedDefinitions:0)},{(edit?plan.RelinkedInstances:0)},{(edit?plan.RelinkedWires:0)},{(edit?plan.RelinkedRemovals:0)},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{(applied-start)*us:F2},{(end-start)*us:F2}");
                        }
                    }
                }
            }
            finally { Simulator.Reset(); Project.ActiveProject=project; Simulator.Pack=pack; EventPlan.RelinkDefinitions=relink; }
        }

        static void VerifyDefinitionGuards145()
        {
            bool relink=EventPlan.RelinkDefinitions;
            try
            {
                EventPlan.RelinkDefinitions=true;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    Simulator.Reset(516);
                    Simulator.Model=model;
                    var c=new Circuit();
                    var source=c.Gate("CLOCK");
                    var gate=c.Gate("NAND",source,source);
                    c.Wire(source,new PinAddress(gate.PinOwnerID,nand.InputPins[0].ID));
                    c.Output(gate);
                    var desc=c.Description("ordered duplicate");
                    var lib=new ChipLibrary(new[]{desc},new[]{clock,nand});
                    var root=Simulator.BuildSimChip(desc,lib);
                    var audio=new SimAudio();
                    Simulator.RunSimulationStep(root,null,audio);
                    var plan=Simulator.Plan;
                    var wire=root.GetSimPinFromAddress(source);
                    long version=Simulator.Revision;
                    var visual=c.Description(desc.Name);
                    visual.SubChips[0].Label="edited";
                    Check(Simulator.TryRelink(root,lib.Compiler.Compile(visual,false)) &&
                        Simulator.Revision==version && plan.RelinkedWires==0,"visual definition triggered rewiring");
                    var revised=c.Description(desc.Name);
                    revised.Wires=new[]{revised.Wires[0],revised.Wires[1],revised.Wires[3]};
                    Check(Simulator.TryRelink(root,lib.Compiler.Compile(revised,false)) &&
                        wire.ConnectedTargetPins.SequenceEqual(root.GetSubChipFromID(gate.PinOwnerID).InputPins),
                        "duplicate wire reordered receiver list");
                    Simulator.RunSimulationStep(root,null,audio);
                    // A valid insertion uses the live plan. A different root
                    // must still be rejected before touching existing wires.
                    c.Gate("CLOCK");
                    Check(Simulator.TryRelink(root,lib.Compiler.Compile(c.Description(desc.Name),false)) &&
                          plan.RelinkedAdditions==1 && root.SubChips.Length==3 && Simulator.Plan==plan,
                          "definition insertion failed");
                    Simulator.RunSimulationStep(root,null,audio);
                    version=Simulator.Revision;
                    var pins=wire.ConnectedTargetPins;
                    Check(!Simulator.TryRelink(root,lib.Compiler.Compile(c.Description("unrelated"),false)) &&
                        Simulator.Revision==version && pins==wire.ConnectedTargetPins && Simulator.Plan==plan &&
                        !string.IsNullOrEmpty(plan.EditFallback),"partial update on layout rejection");
                }
            }
            finally { Simulator.Reset(); EventPlan.RelinkDefinitions=relink; }
        }

        static void VerifyPausedHierarchy145()
        {
            using var log=new StreamWriter(folder+"/paused-hierarchy145.csv"){AutoFlush=true};
            log.WriteLine("model,padding,action,visited_owners,placement_checks,inserted,removed,reused_ops,rank_moves,allocated_bytes,apply_us");
            var clock=library.GetChipDescription("CLOCK");
            var nand=library.GetChipDescription("NAND");
            ChipDescription Leaf(bool add)
            {
                var c=new Circuit();
                c.Output(c.Gate("CLOCK"));
                if(add) c.Gate("NAND");
                return c.Description("paused leaf");
            }
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(int padding in new[]{0,64,4096})
            {
                Simulator.Reset(133);
                Simulator.Model=model;
                var leaf=Leaf(false);
                var lib=new ChipLibrary(new[]{leaf},new[]{clock,nand});
                var c=new Circuit();
                var clk=c.Gate("CLOCK");
                c.Output(clk);
                for(int i=0;i<padding;i++) c.Gate("NAND");
                var desc=c.Description("paused hierarchy");
                const int id=50000;
                desc.SubChips=desc.SubChips.Append(new SubChipDescription{Name=leaf.Name,ID=id}).ToArray();
                var root=Simulator.BuildSimChip(desc,lib);
                var audio=new SimAudio();
                for(int t=0;t<5;t++) Simulator.RunSimulationStep(root,null,audio);
                var plan=Simulator.Plan;
                var timer=root.GetSubChipFromID(clk.PinOwnerID);
                var due=plan.TimerDue(timer);
                long revision=Simulator.Revision;
                long unsupported=Simulator.UnsupportedEdits;
                int original=plan.Count;
                foreach(string action in new[]{"insert","remove","insert","retire"})
                {
                    var next=Leaf(action=="insert");
                    lib.NotifyChipSaved(next);
                    var definition=lib.Compiler.Compile(desc,false);
                    long moved=plan.OrderedMoves;
                    int previous=plan.Count;
                    long bytes=GC.GetAllocatedBytesForCurrentThread();
                    long started=Stopwatch.GetTimestamp();
                    if(action=="retire")
                    {
                        Simulator.RemoveSubChip(root,id);
                        Simulator.ApplyModifications();
                    }
                    else Check(Simulator.TryRelink(root,definition),"paused hierarchy relink "+plan.EditFallback);
                    double us=(Stopwatch.GetTimestamp()-started)*1e6/Stopwatch.Frequency;
                    bytes=AllocatedSince(bytes);
                    moved=plan.OrderedMoves-moved;
                    int inserted=Math.Max(0,plan.Count-previous),removed=Math.Max(0,previous-plan.Count);
                    Check(plan==Simulator.Plan && Simulator.Revision==++revision && Simulator.simulationFrame==5 &&
                          plan.TimerDue(timer)==due && Simulator.UnsupportedEdits==unsupported &&
                          plan.Count==original+(action=="insert" ? 1 : action=="remove" ? 0 : -3) &&
                          moved<=removed+1,"paused hierarchy "+model+"/"+action+"/"+padding);
                    int visited=action=="retire" ? 1 : plan.RelinkedInstances;
                    int compared=action=="retire" ? 0 : plan.ComparedPlacements;
                    Check(compared<=6,"unrelated placement scan "+compared);
                    log.WriteLine($"{model},{padding},{action},{visited},{compared},{inserted},{removed},{previous-removed},{moved},{bytes},{us:F2}");
                }
                Check(!root.TryGetSubChipFromID(id).success,"paused ancestor retained");
                Simulator.RunSimulationStep(root,null,audio);
                Check(plan==Simulator.Plan && root.OutputPins[0].State==timer.OutputPins[0].State,
                    "paused hierarchy resume");
            }
        }

        static void VerifyNestedLayout145()
        {
            var clock=library.GetChipDescription("CLOCK");
            var nand=library.GetChipDescription("NAND");
            var memory=library.GetChipDescription("dev.RAM-8");
            const int size=65;
            ChipDescription Leaf(int version)
            {
                var c=new Circuit();
                var input=c.Input();
                var data=c.Input(version==1 ? PinBitCount.Bit4 : PinBitCount.Bit1);
                var clk=c.Gate("CLOCK");
                var output=c.Output(clk);
                c.Output(data,version==1 ? PinBitCount.Bit4 : PinBitCount.Bit1);
                if(version==1)
                {
                    var other=c.Gate("CLOCK");
                    c.Wire(other,output);
                }
                if(version==2) c.Gate("NAND",input,input);
                var leaf=c.Description("nested layout");
                if(version==1) Array.Reverse(leaf.InputPins);
                return leaf;
            }
            ChipDescription Host(int version)
            {
                var c=new Circuit();
                var input=c.Input();
                var data=c.Input(version==1 ? PinBitCount.Bit4 : PinBitCount.Bit1);
                c.Gate("dev.RAM-8");
                for(int i=0;i<size;i++)
                {
                    c.Wire(input,new PinAddress(500+i,1));
                    c.Wire(data,new PinAddress(500+i,2));
                }
                var output=c.Output(new PinAddress(500,4));
                c.Wire(new PinAddress(501,4),output);
                c.Output(new PinAddress(500,5),version==1 ? PinBitCount.Bit4 : PinBitCount.Bit1);
                var host=c.Description("layout host");
                host.SubChips=host.SubChips.Concat(Enumerable.Range(500,size)
                    .Select(id=>new SubChipDescription{ID=id,Name="nested layout"})).ToArray();
                return host;
            }
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                var expected=new (ulong hash,uint pcg,long draws)[20];
                var reference=new string[20];
                string Trace(SimChip c) => string.Join(" ",c.InputPins.Concat(c.OutputPins).Select(p=>$"{p.ID}={p.State}@{p.latestSourceParentChipID}.{p.latestSourceID}"))+
                    " ["+string.Join(",",c.SubChips.Take(4).Select(s=>s.ID))+"]";
                foreach(bool local in new[]{false,true})
                {
                    Simulator.Reset(132);
                    Simulator.Model=model;
                    var lib=new ChipLibrary(new[]{Leaf(0)},new[]{clock,nand,memory});
                    var root=Simulator.BuildSimChip(Host(0),lib);
                    var audio=new SimAudio();
                    var retained=root.GetSubChipFromID(3);
                    var first=root.GetSubChipFromID(500);
                    var compatible=first.InputPins[0];
                    for(int t=0;t<expected.Length;t++)
                    {
                        if(t is 4 or 9 or 14)
                        {
                            int version=t==4 ? 1 : t==9 ? 2 : 0;
                            lib.NotifyChipSaved(Leaf(version));
                            var def=lib.Compiler.Compile(Host(version),false);
                            if(local)
                            {
                                var plan=Simulator.Plan;
                                long revision=Simulator.Revision;
                                Check(Simulator.TryRelink(root,def) && Simulator.Plan==plan &&
                                    plan.RelinkedAdditions==(version==0 ? 0 : size) &&
                                    plan.RelinkedRemovals==(version==1 ? 0 : size) &&
                                    plan.RelinkedPorts==(version==0 ? 0 : size+1) &&
                                    Simulator.Revision==revision+1,"nested layout transaction "+plan.EditFallback);
                                Check(root.GetSubChipFromID(500)==first && first.InputPins[version==1 ? 1 : 0]==compatible &&
                                      root.GetSimPinFromAddress(new PinAddress(500,1))==compatible &&
                                      root.GetSimPinFromAddress(new PinAddress(500,2)).Width==(version==1 ? 4 : 1),
                                      "nested layout index");
                            }
                            else
                            {
                                var old=root;
                                root=DefinitionCompiler.Instantiate(def,-1,null,root);
                                PreserveOrder(old,root);
                            }
                        }
                        root.InputPins[0].State=(uint)(t&1);
                        root.InputPins[1].State=root.InputPins[1].Width==4 ? 13u : (uint)(t&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        Check(root.GetSubChipFromID(3)==retained,"nested edit reset RAM");
                        var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                        string trace=Trace(root)+" "+Trace(root.GetSubChipFromID(500));
                        if(!local) { expected[t]=state; reference[t]=trace; }
                        else Check(state==expected[t],$"nested layout {model}/{t}: {state} != {expected[t]} {trace} vs {reference[t]}");
                    }
                }
            }
        }

        static void VerifyQueueGrowth145()
        {
            foreach(int start in new[]{0,1,63,64,65,130,4095,4096})
            {
                using var live=new Tree64(new Tree64Layout(start));
                using var later=new Tree64(new Tree64Layout(start));
                using var timers=new Calendar(start);
                var pending=new SortedSet<int>();
                var scheduled=new SortedDictionary<int,long>();
                var random=new Random(145+start);
                int previous=0;
                foreach(int n in new[]{start,1,64,65,129,513,4096,4097,8313})
                {
                    if(n<start || n<=previous) continue;
                    var layout=new Tree64Layout(n);
                    live.Grow(layout);
                    later.Grow(layout);
                    timers.Grow(n);
                    foreach(var pair in scheduled)
                        Check(timers.Deadline(pair.Key)==pair.Value,"growth changed deadline");
                    for(int rank=0;rank<n;rank++)
                        Check(live.Contains(rank)==pending.Contains(rank) &&
                              later.Contains(rank)==(rank<previous && rank%3==0),"growth changed mark");
                    for(int rank=previous;rank<n;rank++)
                    {
                        if(random.Next(4)==0 || rank==n-1) { live.Mark(rank); pending.Add(rank); }
                        if(rank%3==0) later.Mark(rank);
                        if(rank%5==0 || rank==n-1) timers.Schedule(rank,scheduled[rank]=7+rank%4);
                    }
                    Check(timers.Count==scheduled.Count && live.FirstRank()==pending.Min,"lost grown queue root");
                    previous=n;
                }
                foreach(int rank in pending)
                    Check(live.FirstRank()==rank && live.Take(live.FirstChunk())==rank,"growth rank order");
                for(int tick=7;tick<=10;tick++)
                {
                    timers.Wake(tick,live);
                    foreach(var pair in scheduled)
                        if(pair.Value==tick) Check(live.FirstRank()==pair.Key && live.Unmark(pair.Key),"growth wake");
                    Check(live.Empty,"duplicate wake after growth");
                }
                later.MarkAll();
                for(int i=0;i<previous;i+=64)
                    Check(later.Full(i>>6) && later.TakeChunk(i>>6)!=0,"grown dense leaf");
                Check(later.Empty && timers.Count==0,"growth drain");
            }
        }

        static void VerifyStagedCommands145()
        {
            var ram=library.GetChipDescription("dev.RAM-8");
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                Simulator.Reset(784);
                Simulator.Model=model;
                var c=new Circuit();
                var clk=c.Gate("CLOCK");
                var output=c.Output(clk);
                var mem=c.Gate("dev.RAM-8");
                var root=Simulator.BuildSimChip(c.Description("transaction"),library);
                var audio=new SimAudio();
                Simulator.RunSimulationStep(root,null,audio);
                var original=root.GetSubChipFromID(mem.PinOwnerID);
                var state=Digest(root,1);
                var version=Simulator.Revision;
                var random=Simulator.rng;
                var draws=random.draws;
                var schedule=Simulator.Plan.CaptureSchedule();
                for(int i=0;i<4;i++)
                {
                    if(i!=3) Simulator.RemoveConnection(root,clk,output);
                    Simulator.AddSubChip(root,ram,library,909,null);
                    if(i==0) Simulator.AddSubChip(root,ram,library,909,null);
                    if(i==1) Simulator.RemoveConnection(root,clk,output);
                    if(i==2) Simulator.Configure(original,new uint[300]);
                    if(i==3) Simulator.RemoveSubChip(root,clk.PinOwnerID);
                    bool rejected=false;
                    try { Simulator.ApplyModifications(); }
                    catch(InvalidOperationException) { rejected=true; }
                    catch(ArgumentException) { rejected=true; }
                    Check(rejected && !Simulator.PendingEdits && Simulator.Revision==version &&
                          Simulator.rng==random && random.draws==draws && Digest(root,1)==state && schedule() &&
                          root.GetSimPinFromAddress(output).numInputConnections==1 && !root.TryGetSubChipFromID(909).success,
                          "partial edit after validation failure");
                }
                var data=new uint[]{123};
                Simulator.Configure(original,data);
                data[0]=456;
                Simulator.ApplyModifications();
                Check(original.InternalState[0]==123,"mutable command payload");
                Simulator.RemoveSubChip(root,mem.PinOwnerID);
                Simulator.AddSubChip(root,ram,library,mem.PinOwnerID,null);
                Simulator.Configure(original,data);
                Simulator.ApplyModifications();
                var live=root.GetSubChipFromID(mem.PinOwnerID);
                var value=live.InternalState[0];
                version=Simulator.Revision;
                Simulator.Configure(original,data);
                Simulator.ApplyModifications();
                Check(live!=original && original.InternalState[0]==123 && live.InternalState[0]==value &&
                    Simulator.Revision==version,"retired target accepted stale command");
            }
        }

        static void VerifyRollback145()
        {
            var clk=library.GetChipDescription("CLOCK");
            var ram=library.GetChipDescription("dev.RAM-8");
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[30];
                for(int failure=0;failure<=8;failure++)
                {
                    Simulator.Reset(2197);
                    Simulator.Model=model;
                    var c=new Circuit();
                    var a=c.Gate("CLOCK");
                    var b=c.Gate("CLOCK");
                    var mem=c.Gate("dev.RAM-8");
                    var output=c.Output(a);
                    c.Wire(a,output);
                    c.Wire(b,output);
                    var desc=c.Description("rollback");
                    var lib=new ChipLibrary(new[]{desc},new[]{clk,ram});
                    var root=Simulator.BuildSimChip(desc,lib);
                    var original=root.GetSubChipFromID(a.PinOwnerID);
                    var memory=root.GetSubChipFromID(mem.PinOwnerID);
                    var data=memory.InternalState;
                    var source=root.GetSimPinFromAddress(a);
                    var oldEdge=source.EdgeGeneration(0);
                    var retainedEdge=source.EdgeGeneration(1);
                    Check(oldEdge!=retainedEdge,"parallel edge identity");
                    var audio=new SimAudio();
                    for(int tick=0;tick<expected.Length;tick++)
                    {
                        if(tick==5 && failure!=0)
                        {
                            var plan=Simulator.Plan;
                            var schedule=plan.CheckpointWork();
                            var revision=Simulator.Revision;
                            var before=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            long recoveries=Simulator.RecoveredEdits;
                            int step=0;
                            bool aborted=false;
                            Simulator.EditFault=()=>
                            {
                                if(++step==failure || failure==8) throw new ApplicationException("edit interruption");
                            };
                            try
                            {
                                if(failure==8)
                                {
                                    var after=c.Description(desc.Name);
                                    after.SubChips=after.SubChips.Skip(1).ToArray();
                                    after.Wires=after.Wires.Skip(2).ToArray();
                                    Simulator.TryRelink(root,lib.Compiler.Compile(after,false));
                                }
                                else
                                {
                                    Simulator.Configure(memory,new uint[]{123,456});
                                    Simulator.RemoveConnection(root,a,output);
                                    Simulator.RemoveConnection(root,a,output);
                                    Simulator.RemoveSubChip(root,a.PinOwnerID);
                                    Simulator.AddSubChip(root,ram,lib,a.PinOwnerID,null);
                                    Simulator.AddPin(root,902,true,1);
                                    Simulator.AddConnection(root,new PinAddress(902,0),output);
                                    Simulator.ApplyModifications();
                                }
                            }
                            catch(ApplicationException ex) when(ex.Message=="edit interruption") { aborted=true; }
                            finally { Simulator.EditFault=null; }
                            Check(aborted && Simulator.RecoveredEdits==recoveries+1 && Simulator.Revision==revision &&
                                Simulator.simulationFrame==tick && !Simulator.PendingEdits &&
                                root.GetSubChipFromID(a.PinOwnerID)==original && !original.Retired && memory.InternalState==data &&
                                source.EdgeGeneration(0)==oldEdge && source.EdgeGeneration(1)==retainedEdge &&
                                before==(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws),
                                $"rollback state {model}/{failure}");
                            Check(schedule(),$"rollback schedule {model}/{failure}");
                        }
                        if(tick==12)
                        {
                            Simulator.RemoveConnection(root,a,output);
                            Simulator.AddConnection(root,a,output);
                            Simulator.ApplyModifications();
                            Check(source.EdgeGeneration(0)==retainedEdge && source.EdgeGeneration(1)!=oldEdge,
                                "parallel edge reuse");
                        }
                        if(tick==19)
                        {
                            Simulator.RemoveConnection(root,a,output);
                            Simulator.RemoveConnection(root,a,output);
                            Simulator.RemoveSubChip(root,a.PinOwnerID);
                            Simulator.AddSubChip(root,clk,lib,a.PinOwnerID,null);
                            Simulator.AddConnection(root,a,output);
                            Simulator.ApplyModifications();
                            var replacement=root.GetSubChipFromID(a.PinOwnerID);
                            Check(original.Generation!=replacement.Generation && source.Generation!=replacement.OutputPins[0].Generation &&
                                original.Retired && original.Template.Generation==replacement.Template.Generation,
                                "instance generation reused");
                        }
                        Simulator.RunSimulationStep(root,null,audio);
                        var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                        if(failure==0) expected[tick]=state;
                        else Check(state==expected[tick],$"rollback replay {model}/{failure}/{tick}: {state} vs {expected[tick]}");
                    }
                }
            }
        }

        static void VerifyBusReplacement145()
        {
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack;
            try
            {
                var origin=library.GetChipDescription("BUS-1");
                var end=library.GetChipDescription("BUS-TERMINUS-1");
                var wide=library.GetChipDescription("BUS-4");
                var wideEnd=library.GetChipDescription("BUS-TERMINUS-4");
                var clock=library.GetChipDescription("CLOCK");
                var c=new Circuit();
                var clk=c.Gate(clock.Name);
                var source=c.Gate(origin.Name,clk);
                var target=new PinAddress(500,end.InputPins[0].ID);
                c.Wire(source,target);
                c.Output(source);
                var desc=c.Description("paired bus");
                desc.SubChips[1].InternalData=new uint[]{500,0};
                desc.SubChips=desc.SubChips.Append(new SubChipDescription{ID=500,Name=end.Name,
                    InternalData=new[]{(uint)source.PinOwnerID,1u}}).ToArray();
                for(int i=0;i<desc.Wires.Length;i++) desc.Wires[i].Points=new UnityEngine.Vector2[2];
                var lib=new ChipLibrary(new[]{desc},new[]{clock,origin,end,wide,wideEnd});
                var project=new Project(new ProjectDescription{ProjectName="MainTest",DeterministicSeed=813},lib);
                lib.CacheDirectory=null;
                lib.InvalidatePlans();
                project.controller=new ChipInteractionController(project);
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    Simulator.Reset(813);
                    Simulator.Model=model;
                    var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(desc,lib);
                    Check(!failed,"bus host load");
                    dev.SetSimChip(Simulator.BuildSimChip(desc,lib));
                    project.SetNewActiveDevChip(dev);
                    var root=dev.SimChip;
                    var audio=new SimAudio();
                    Simulator.RunSimulationStep(root,null,audio);
                    var plan=Simulator.Plan;
                    var retained=root.GetSubChipFromID(clk.PinOwnerID);
                    for(int i=0;i<20;i++)
                    {
                        bool changed=i%2==0;
                        long revision=Simulator.Revision;
                        if(i==0)
                        {
                            var replacement=new SubChipInstance(wide,new SubChipDescription{ID=source.PinOwnerID,Name=wide.Name});
                            Check(dev.UndoController.ReplaceSubChip(dev.GetSubchips().Single(s=>s.ID==source.PinOwnerID),replacement),
                                "bus replacement rejected");
                        }
                        else if(changed) dev.UndoController.TryRedo();
                        else dev.UndoController.TryUndo();
                        Simulator.ApplyModifications();
                        Simulator.RunSimulationStep(root,null,audio);
                        var line=dev.Wires.Single(w=>w.IsBusWire);
                        var from=(SubChipInstance)line.SourcePin.parent;
                        var to=(SubChipInstance)line.TargetPin.parent;
                        Check(Simulator.Revision==revision+1 && plan==Simulator.Plan && root.GetSubChipFromID(clk.PinOwnerID)==retained &&
                            from.ID==source.PinOwnerID && to.ID==500 && from.LinkedBusPairID==to.ID && to.LinkedBusPairID==from.ID &&
                            from.Description==(changed ? wide : origin) && to.Description==(changed ? wideEnd : end) &&
                            to.BusIsFlipped && dev.Wires.Count==(changed ? 1 : 3) && line.BitWires.Length==(changed ? 4 : 1) &&
                            root.GetSubChipFromID(500).InputPins[0].numInputConnections==1 &&
                            root.OutputPins[0].numInputConnections==(changed ? 0 : 1),$"paired bus {model}/{i}");
                    }
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; }
        }

        static void VerifyCallbackReplacement145()
        {
            var fn=new ChipDescription { Name="mutable probe",ChipType=(ChipType)9146,
                InputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                OutputPins=new[]{new PinDescription{ID=2,BitCount=PinBitCount.Bit1}},
                SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
            var c=new Circuit();
            var x=c.Input();
            var y=c.Input();
            var output=c.Output(x);
            c.Wire(y,output);
            var host=c.Description("callback host");
            var lib=new ChipLibrary(new[]{host},new[]{fn});
            var calls=new List<(long tick,int id,uint input)>();
            lib.RegisterLogic(fn.ChipType,new LogicExtension((chip,tick)=>
            {
                var input=chip.InputPins[0].State;
                calls.Add((tick,chip.ID,input));
                chip.OutputPins[0].State=Simulator.RandomBool() ? input : 1;
            },"mutable opaque"));
            bool saved=EventPlan.LocalEnabled;
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new (ulong state,uint pcg,long draws)[112];
                    var reference=new List<(long tick,int id,uint input)>();
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(881);
                        Simulator.Model=model;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(host,lib);
                        var audio=new SimAudio();
                        calls.Clear();
                        void Add(int id)
                        {
                            Simulator.AddSubChip(root,fn,lib,id,null);
                            Simulator.AddConnection(root,x,new PinAddress(id,1));
                            Simulator.AddConnection(root,new PinAddress(id,2),output);
                        }
                        void Drop(int id)
                        {
                            Simulator.RemoveConnection(root,new PinAddress(id,2),output);
                            Simulator.RemoveConnection(root,x,new PinAddress(id,1));
                            Simulator.RemoveSubChip(root,id);
                        }
                        for(int t=0;t<expected.Length;t++)
                        {
                            var plan=Simulator.Plan;
                            if(t==1) { Add(10); Add(11); }
                            if(t==3) { Drop(10); Add(10); }
                            if(t==5) { Drop(11); Add(12); }
                            if(t==102) { Drop(10); Drop(12); }
                            Simulator.ApplyModifications();
                            root.InputPins[0].State=(uint)(t&1);
                            root.InputPins[1].State=(uint)((t>>1)&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(!enabled) expected[t]=state;
                            else Check((t==0 || plan==Simulator.Plan) && state==expected[t],
                                $"callback replacement {model}/{t}: {state} vs {expected[t]}");
                        }
                        if(!enabled) reference.AddRange(calls);
                        else Check(calls.Count==202 && calls.SequenceEqual(reference),"callback order "+model);
                    }
                }
            }
            finally { EventPlan.LocalEnabled=saved; }
        }

        static void VerifyCollapsedDefinition145()
        {
            bool tables=Simulator.UseTables;
            try
            {
                Simulator.UseTables=true;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                ChipDescription Leaf(bool change)
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input();
                    c.Output(c.Gate("NAND",change ? y : x,change ? y : x));
                    return c.Description("collapsed part");
                }
                var c=new Circuit();
                var a=c.Input();
                var b=c.Input();
                c.Gate("CLOCK");
                c.Wire(a,new PinAddress(50,1));
                c.Wire(b,new PinAddress(50,2));
                c.Output(new PinAddress(50,4));
                c.Output(a);
                var host=c.Description("collapsed host");
                host.SubChips=host.SubChips.Append(new SubChipDescription{ID=50,Name="collapsed part"}).ToArray();
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new uint[16];
                    foreach(int mode in new[]{0,1,2})
                    {
                        bool local=mode!=0;
                        Simulator.Reset(887);
                        Simulator.Model=model;
                        var lib=new ChipLibrary(new[]{Leaf(false)},new[]{nand,clock});
                        var root=Simulator.BuildSimChip(host,lib);
                        var retained=root.GetSubChipFromID(3);
                        var neighbor=root.InputPins[0].ConnectedTargetPins[1];
                        long wire=root.InputPins[0].EdgeGeneration(1);
                        var audio=new SimAudio();
                        for(int t=0;t<expected.Length;t++)
                        {
                            var plan=Simulator.Plan;
                            if(t==2)
                            {
                                Simulator.AddPin(root,777,true,1);
                                Simulator.RemovePin(root,777);
                                Simulator.ApplyModifications();
                                Check(root.Template==null,"host layout should be invalidated by edits");
                            }
                            if(t is 4 or 10)
                            {
                                lib.NotifyChipSaved(Leaf(t==4));
                                if(mode==2)
                                {
                                    Simulator.RefreshDependencies(root,lib,new[]{host.SubChips[^1]});
                                    Simulator.ApplyModifications();
                                    Check(root.InputPins[0].ConnectedTargetPins[1]==neighbor &&
                                          root.InputPins[0].EdgeGeneration(1)==wire,"unrelated root fanout moved");
                                }
                                else
                                {
                                    var def=lib.Compiler.Compile(host,false);
                                    if(local) Check(Simulator.TryRelink(root,def),"collapsed relink "+plan.EditFallback);
                                    else root=DefinitionCompiler.Instantiate(def,-1,null,root);
                                }
                            }
                            root.InputPins[0].State=(uint)(t&1);
                            root.InputPins[1].State=1-root.InputPins[0].State;
                            Simulator.RunSimulationStep(root,null,audio);
                            if(!local) expected[t]=root.OutputPins[0].State;
                            else Check(root.OutputPins[0].State==expected[t] && (t==0 || Simulator.Plan==plan) &&
                                root.GetSubChipFromID(3)==retained,$"collapsed state {model}/{t}");
                        }
                    }
                }
            }
            finally { Simulator.UseTables=tables; }
        }

        static void VerifyNestedCallbacks145()
        {
            var fn=new ChipDescription { Name="ordered probe",ChipType=(ChipType)9147,
                InputPins=Array.Empty<PinDescription>(),
                OutputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
            var nand=library.GetChipDescription("NAND");
            ChipDescription Leaf(bool extra)
            {
                var c=new Circuit();
                var gate=c.Gate("NAND");
                c.Wire(gate,new PinAddress(gate.PinOwnerID,nand.InputPins[0].ID));
                var output=c.Output(new PinAddress(90,1));
                if(extra) c.Wire(new PinAddress(91,1),output);
                var leaf=c.Description("shared callback");
                leaf.SubChips=leaf.SubChips.Concat(Enumerable.Range(90,extra ? 2 : 1)
                    .Select(id=>new SubChipDescription{ID=id,Name=fn.Name})).ToArray();
                return leaf;
            }
            var circuit=new Circuit();
            for(int i=0;i<17;i++)
                circuit.Output(new PinAddress(50+i,2));
            var host=circuit.Description("ordered callback host");
            host.SubChips=Enumerable.Range(50,17).Select(id=>new SubChipDescription{ID=id,Name="shared callback"}).ToArray();
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                var expected=new (ulong hash,uint pcg,long draws)[110];
                var reference=new List<(long tick,int parent,int id)>();
                foreach(bool local in new[]{false,true})
                {
                    Simulator.Reset(353);
                    Simulator.Model=model;
                    var calls=new List<(long tick,int parent,int id)>();
                    var lib=new ChipLibrary(new[]{Leaf(false)},new[]{fn,nand});
                    lib.RegisterLogic(fn.ChipType,new LogicExtension((chip,tick)=>
                    {
                        calls.Add((tick,chip.Parent.ID,chip.ID));
                        chip.OutputPins[0].State=Simulator.RandomBool() ? 1u : 0u;
                    },"hierarchy"));
                    var root=Simulator.BuildSimChip(host,lib);
                    var audio=new SimAudio();
                    for(int t=0;t<expected.Length;t++)
                    {
                        if(t is 4 or 13 or 32 or 105)
                        {
                            lib.NotifyChipSaved(Leaf(t is 4 or 32));
                            var definition=lib.Compiler.Compile(host,false);
                            if(local)
                            {
                                var plan=Simulator.Plan;
                                Check(Simulator.TryRelink(root,definition) && plan==Simulator.Plan,
                                    "nested callback fallback "+plan.EditFallback);
                            }
                            else
                            {
                                var prior=root;
                                root=DefinitionCompiler.Instantiate(definition,-1,null,prior);
                                PreserveOrder(prior,root);
                            }
                        }
                        Simulator.RunSimulationStep(root,null,audio);
                        var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                        if(!local) expected[t]=state;
                        else Check(expected[t]==state,$"nested callback {model}/{t}: {state} vs {expected[t]}");
                    }
                    if(!local) reference.AddRange(calls);
                    else Check(calls.SequenceEqual(reference),"nested callback order "+model);
                }
            }
        }

        static void VerifyRootExpansion145()
        {
            bool tables=Simulator.UseTables, local=EventPlan.LocalEnabled;
            try
            {
                Simulator.UseTables=true;
                var nand=library.GetChipDescription("NAND");
                var c=new Circuit();
                var a=c.Input();
                var b=c.Input();
                var gate=c.Gate("NAND",a,b);
                var output=c.Output(gate);
                var host=c.Description("editable compiled root");
                var left=new PinAddress(gate.PinOwnerID,nand.InputPins[0].ID);
                var right=new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID);
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new uint[23];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(187);
                        Simulator.Model=model;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(host,library);
                        var pins=root.InputPins;
                        var audio=new SimAudio();
                        var previous=Simulator.ExpandedRoots;
                        var unsupported=Simulator.UnsupportedEdits;
                        EventPlan expanded=null;
                        for(int t=0;t<expected.Length;t++)
                        {
                            if(t==4 || t==11)
                            {
                                Check(t!=4 || Simulator.Plan.CollapsedRoot,"test root did not compile to one operation");
                                Simulator.RemoveConnection(root,a,left);
                                Simulator.RemoveConnection(root,t==4 ? b : a,right);
                                Simulator.RemoveConnection(root,gate,output);
                                Simulator.RemoveSubChip(root,gate.PinOwnerID);
                                Simulator.AddSubChip(root,nand,library,gate.PinOwnerID,null);
                                Simulator.AddConnection(root,a,left);
                                Simulator.AddConnection(root,t==4 ? a : b,right);
                                Simulator.AddConnection(root,gate,output);
                                Simulator.ApplyModifications();
                            }
                            root.InputPins[0].State=(uint)(t&1);
                            root.InputPins[1].State=(uint)((t>>1)&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            if(!enabled) expected[t]=root.OutputPins[0].State;
                            else if(t>=4)
                            {
                                expanded??=Simulator.Plan;
                                Check(root.OutputPins[0].State==expected[t] && root.InputPins==pins &&
                                    !expanded.CollapsedRoot && Simulator.Plan==expanded &&
                                    Simulator.ExpandedRoots==previous+1 && Simulator.UnsupportedEdits==unsupported,
                                    $"root expansion {model}/{t}");
                            }
                        }
                    }
                }
            }
            finally { Simulator.UseTables=tables; EventPlan.LocalEnabled=local; }
        }

        static void VerifyNestedTimers145()
        {
            bool local=EventPlan.LocalEnabled;
            try
            {
                var clock=library.GetChipDescription("CLOCK");
                var nand=library.GetChipDescription("NAND");
                var child=new Circuit();
                var clk=child.Gate("CLOCK");
                child.Gate("NAND");
                child.Output(clk);
                var nested=child.Description("nested clock");
                var c=new Circuit();
                c.Output(new PinAddress(111,nested.OutputPins[0].ID));
                var host=c.Description("nested calendar");
                host.SubChips=new[]{new SubChipDescription{ID=111,Name=nested.Name}};
                var lib=new ChipLibrary(new[]{nested,host},new[]{clock,nand});
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new (ulong hash,ulong meta,uint pcg,long draws)[48];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(337);
                        Simulator.Model=model;
                        EventPlan.LocalEnabled=enabled;
                        var root=Simulator.BuildSimChip(host,lib);
                        var timer=root.GetSubChipFromID(111).GetSubChipFromID(clk.PinOwnerID);
                        var audio=new SimAudio();
                        for(int t=0;t<expected.Length;t++)
                        {
                            var plan=Simulator.Plan;
                            long before=Simulator.OrderedChildren;
                            if(t%4==3 || t%4==0 && t>0)
                            {
                                long due=plan.TimerDue(timer);
                                if(t%4==3) Simulator.AddSubChip(root,nand,lib,901,null);
                                else Simulator.RemoveSubChip(root,901);
                                Simulator.ApplyModifications();
                                if(enabled) Check(plan.TimerDue(timer)==due,"nested timer lost before tick");
                            }
                            Simulator.RunSimulationStep(root,null,audio);
                            if(enabled && model==PropagationModel.SimpleDLS && EventPlan.StableSections &&
                               EventPlan.StableTimers && EventPlan.StableWires && t>=3)
                                Check(before==Simulator.OrderedChildren,"nested order pass "+t);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(!enabled) expected[t]=state;
                            else Check((t==0 || plan==Simulator.Plan) && state==expected[t],$"nested timer {model}/{t}");
                        }
                    }
                }
            }
            finally { EventPlan.LocalEnabled=local; }
        }

        static void VerifyUndoGroups145()
        {
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack;
            try
            {
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                var c=new Circuit();
                c.Output(c.Gate("CLOCK"));
                var desc=c.Description("undo host");
                var lib=new ChipLibrary(new[]{desc},new[]{nand,clock});
                var project=new Project(new ProjectDescription{ProjectName="MainTest",DeterministicSeed=71},lib);
                lib.CacheDirectory=null;
                lib.InvalidatePlans();
                project.controller=new ChipInteractionController(project);
                foreach(var propagation in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    Simulator.Reset(71);
                    Simulator.Model=propagation;
                    Simulator.GroupEdits=EventPlan.LocalEnabled=true;
                    var dev=new DevChipInstance();
                    dev.SetSimChip(Simulator.BuildSimChip(desc,lib));
                    project.SetNewActiveDevChip(dev);
                    var audio=new SimAudio();
                    Simulator.RunSimulationStep(dev.SimChip,null,audio);
                    var plan=Simulator.Plan;
                    var random=new Random(831);
                    int cursor=0,limit=0;
                    for(int t=0;t<100;t++)
                    {
                        int action=random.Next(3);
                        if(action==0 && cursor>0) { dev.UndoController.TryUndo(); cursor--; }
                        else if(action==1 && cursor<limit) { dev.UndoController.TryRedo(); cursor++; }
                        else
                        {
                            var group=new List<IMoveable>();
                            for(int j=0;j<3;j++)
                            {
                                var child=new SubChipInstance(nand,new SubChipDescription{Name=nand.Name,ID=100+3*t+j});
                                dev.AddNewSubChip(child,false);
                                group.Add(child);
                            }
                            dev.UndoController.RecordAddElements(group,false);
                            limit=++cursor;
                        }
                        Simulator.ApplyModifications();
                        Simulator.RunSimulationStep(dev.SimChip,null,audio);
                        Check(dev.Elements.Count==3*cursor && dev.SimChip.SubChips.Length==1+3*cursor &&
                              dev.Elements.All(e=>dev.SimChip.TryGetSubChipFromID(e.ID).success) &&
                              plan==Simulator.Plan && Simulator.simulationFrame==t+2,"undo group "+t);
                    }
                    var output=new DevPinInstance(new PinDescription{ID=9011,BitCount=PinBitCount.Bit1},false);
                    dev.AddNewDevPin(output,false);
                    dev.UndoController.RecordAddElements(new List<IMoveable>{output},false);
                    long generation=0;
                    for(int i=0;i<3;i++)
                    {
                        if(i==1) dev.UndoController.TryUndo();
                        if(i==2) dev.UndoController.TryRedo();
                        long revision=Simulator.Revision,frame=Simulator.simulationFrame;
                        Simulator.ApplyModifications();
                        var live=dev.SimChip.IndexedPort(output.ID);
                        Check((live==null)==(i==1) && Simulator.Revision==revision+1 &&
                              Simulator.simulationFrame==frame && Simulator.Plan==plan,"paused port undo "+i);
                        if(i==0) generation=live.Generation;
                        if(i==2) Check(live.Generation!=generation,"redo reused a port generation");
                        Simulator.RunSimulationStep(dev.SimChip,null,audio);
                        Check(Simulator.simulationFrame==frame+1,"port undo step");
                    }
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; }
        }

        static void VerifyConnectedReplacement145()
        {
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack,local=EventPlan.LocalEnabled;
            try
            {
                ChipDescription Part(bool wide)
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input(wide ? PinBitCount.Bit4 : PinBitCount.Bit1);
                    c.Output(c.Gate("NAND",x,wide ? x : y));
                    var part=c.Description(wide ? "wider" : "original");
                    if(wide) Array.Reverse(part.InputPins);
                    return part;
                }
                var first=Part(false);
                var second=Part(true);
                var host=new Circuit();
                var clk=host.Gate("CLOCK");
                host.Output(clk);
                const int id=501;
                var input=new PinAddress(id,first.InputPins[0].ID);
                host.Wire(clk,input);
                host.Wire(clk,new PinAddress(id,first.InputPins[1].ID));
                host.Wire(clk,input);
                host.Output(new PinAddress(id,first.OutputPins[0].ID));
                var desc=host.Description("replacement host");
                desc.SubChips=desc.SubChips.Append(new SubChipDescription{ID=id,Name=first.Name}).ToArray();
                for(int i=0;i<desc.Wires.Length;i++) desc.Wires[i].Points=new UnityEngine.Vector2[2];
                var lib=new ChipLibrary(new[]{first,second,desc},new[]{library.GetChipDescription("NAND"),library.GetChipDescription("CLOCK")});
                var project=new Project(new ProjectDescription{ProjectName="MainTest",DeterministicSeed=814},lib);
                lib.CacheDirectory=null;
                lib.InvalidatePlans();
                project.controller=new ChipInteractionController(project);
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new (ulong hash,ulong metadata,uint pcg,long draws)[36];
                    foreach(bool enabled in new[]{false,true})
                    {
                        Simulator.Reset(814);
                        Simulator.Model=model;
                        EventPlan.LocalEnabled=enabled;
                        var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(desc,lib);
                        Check(!failed,"replacement host load");
                        dev.SetSimChip(Simulator.BuildSimChip(desc,lib));
                        project.SetNewActiveDevChip(dev);
                        var audio=new SimAudio();
                        var root=dev.SimChip;
                        var clock=root.GetSubChipFromID(clk.PinOwnerID);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var plan=Simulator.Plan;
                            long revision=Simulator.Revision;
                            if(t==2)
                            {
                                var replacement=new SubChipInstance(second,new SubChipDescription{ID=id,Name=second.Name});
                                Check(dev.UndoController.ReplaceSubChip(dev.GetSubchips().Single(s=>s.ID==id),replacement),"replace");
                            }
                            else if(t>2 && t<32)
                            {
                                if(t%2==1) dev.UndoController.TryUndo();
                                else dev.UndoController.TryRedo();
                            }
                            Simulator.ApplyModifications();
                            Simulator.RunSimulationStep(root,null,audio);
                            Simulator.RestoreViews();
                            var current=dev.GetSubchips().Single(s=>s.ID==id);
                            bool wide=t>=2 && t<32 && t%2==0;
                            Check(current.Description==(wide ? second : first) && dev.Wires.Count==(wide ? 4 : 5) &&
                                dev.Wires.Count(w=>w.TargetPin.parent==current && w.TargetPin.Address.PinID==input.PinID)==2 &&
                                dev.Wires[^1].SourcePin.parent==current && root.GetSubChipFromID(clk.PinOwnerID)==clock &&
                                Simulator.Revision==revision+(t>=2 && t<32 ? 1 : 0),"replacement wiring "+t);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(!enabled) expected[t]=state;
                            else Check(state==expected[t] && (t==0 || plan==Simulator.Plan),$"replacement {model}/{t}");
                        }
                    }
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; EventPlan.LocalEnabled=local; }
        }

        static void VerifyRootResolverEdits145()
        {
            bool sparse=EventPlan.SparseBuses;
            try
            {
                Simulator.Model=PropagationModel.Snapshot;
                var bus=library.GetChipDescription("BUS-1");
                foreach(int n in new[]{1,65,1024})
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input();
                    var a=c.Output(x);
                    c.Wire(y,a);
                    var last=c.Gate("BUS-1",x);
                    c.Wire(y,new PinAddress(last.PinOwnerID,bus.InputPins[0].ID));
                    c.Output(last);
                    for(int j=1;j<n;j++) c.Gate("NAND");
                    var desc=c.Description("root conflict prefix");
                    var expected=new (ulong hash,uint pcg,long draws)[40];
                    foreach(bool indexed in new[]{false,true})
                    foreach(bool local in new[]{false,true})
                    {
                        Simulator.Reset(715);
                        EventPlan.SparseBuses=indexed;
                        EventPlan.LocalEnabled=local;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        Func<bool> retained=null;
                        var input=new PinAddress(8001,0);
                        var output=new PinAddress(8002,0);
                        var later=new PinAddress(8003,0);
                        void Add(PinAddress src,PinAddress dst)=>Simulator.AddConnection(root,src,dst);
                        void Drop(PinAddress src,PinAddress dst)=>Simulator.RemoveConnection(root,src,dst);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            switch(t%10)
                            {
                                case 1:
                                    Simulator.AddPin(root,8001,true,1);
                                    Simulator.AddPin(root,8002,false,1);
                                    Simulator.AddPin(root,8003,false,1);
                                    Add(input,output); Add(x,output); Add(y,later); Add(input,later);
                                    break;
                                case 2: Add(input,a); Add(last,output); break;
                                case 3: Drop(y,a); Drop(x,a); break;
                                case 4:
                                    Drop(x,output); Drop(input,output); Drop(last,output);
                                    Simulator.RemovePin(root,8002);
                                    break;
                                case 5: Add(y,a); Add(x,a); break;
                                case 6:
                                    Simulator.AddPin(root,8002,false,1);
                                    Add(last,output); Add(input,output); Add(y,output);
                                    break;
                                case 7: Drop(input,later); Drop(y,later); Simulator.RemovePin(root,8003); break;
                                case 8: Drop(input,a); Drop(last,output); Drop(y,output); break;
                                case 9:
                                    Drop(input,output);
                                    Simulator.RemovePin(root,8001); Simulator.RemovePin(root,8002);
                                    break;
                            }
                            Simulator.ApplyModifications();
                            for(int j=0;j<root.InputPins.Length;j++) root.InputPins[j].State=(uint)((t+j)&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            var plan=Simulator.Plan;
                            var state=(Digest(root,1),Simulator.Pcg,Simulator.rng.draws);
                            if(!indexed && !local) expected[t]=state;
                            else Check(expected[t]==state,$"root conflict order {n}/{indexed}/{local}/{t}");
                            if(!local) continue;
                            retained??=plan.CaptureResolverStorage();
                            Check((t==0 || plan==prior) && retained(),"root edit replaced resolver index");
                        }
                    }
                }
            }
            finally { Simulator.Reset(); EventPlan.SparseBuses=sparse; }
        }

        static void VerifyNestedBranches145()
        {
            if(!EventPlan.MixedEnabled || !EventPlan.StableWires || !EventPlan.StableSections ||
               !EventPlan.StableTimers || !EventPlan.BranchWires) return;
            using var log=new StreamWriter(folder+"/nested-branches145.csv"){AutoFlush=true};
            log.WriteLine("padding,burst,sections,wires,ordered,checks,permutations,sparse,max_choices,hash,metadata,draws,pcg");
            var model=Simulator.Model;
            bool local=EventPlan.LocalEnabled,burst=Simulator.Burst;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                var leaf=new Circuit();
                var signal=leaf.Input();
                var x=leaf.Gate("NAND",signal,signal);
                var y=leaf.Gate("NAND",x,signal);
                var z=leaf.Gate("NAND",x,x);
                var port=leaf.Output(leaf.Gate("NAND",y,z));
                var part=leaf.Description("branch part");
                var lib=new ChipLibrary(new[]{part},new[]{clock,nand});
                foreach(int padding in new[]{0,129,4096})
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var b=c.Input();
                    c.Output(c.Gate("CLOCK"));
                    var entry=new PinAddress(8000,signal.PinOwnerID);
                    var middle=new PinAddress(8000,port.PinOwnerID);
                    var second=new PinAddress(8001,signal.PinOwnerID);
                    var exit=new PinAddress(8001,port.PinOwnerID);
                    c.Wire(a,entry);
                    c.Wire(middle,second);
                    var output=c.Output(exit);
                    for(int i=0;i<padding;i++) c.Gate("NAND");
                    var host=c.Description("branch host");
                    host.SubChips=host.SubChips.Concat(new[]{new SubChipDescription{ID=8000,Name=part.Name},
                        new SubChipDescription{ID=8001,Name=part.Name}}).ToArray();
                    var expected=new (ulong hash,ulong metadata,long draws,uint pcg)[14];
                    var immediate=new (ulong hash,ulong metadata,long draws,uint pcg)[expected.Length];
                    foreach(int mode in new[]{0,1,2})
                    {
                        Simulator.Reset(303);
                        EventPlan.LocalEnabled=mode!=0;
                        Simulator.Burst=mode==2 && burst;
                        var root=Simulator.BuildSimChip(host,lib);
                        var audio=new SimAudio();
                        EventPlan plan=null;
                        MixedPlan mixed=null;
                        long ordered=0,maxChoices=0;
                        for(int t=0;t<expected.Length;t++)
                        {
                            switch(t)
                            {
                                case 1: Simulator.AddSubChip(root,nand,lib,9000,null); break;
                                case 2: Simulator.RemoveSubChip(root,9000); break;
                                case 3: Simulator.RemoveConnection(root,a,entry); break;
                                case 4: Simulator.AddConnection(root,b,entry); break;
                                case 5: Simulator.RemoveConnection(root,middle,second); break;
                                case 6: Simulator.AddConnection(root,middle,second); break;
                                case 7: Simulator.RemoveConnection(root,exit,output); break;
                                case 8: Simulator.AddConnection(root,exit,output); break;
                                case 9:
                                    Simulator.RemoveConnection(root,b,entry);
                                    Simulator.AddConnection(root,a,entry);
                                    break;
                                case 10: Simulator.AddSubChip(root,nand,lib,9000,null); break;
                                case 11: Simulator.RemoveSubChip(root,9000); break;
                                case 12:
                                    Simulator.RemoveConnection(root,a,entry);
                                    Simulator.AddConnection(root,exit,entry);
                                    break;
                                case 13:
                                    Simulator.RemoveConnection(root,exit,entry);
                                    Simulator.AddConnection(root,a,entry);
                                    break;
                            }
                            Simulator.ApplyModifications();
                            root.InputPins[0].State=(uint)(t&1);
                            root.InputPins[1].State=1-root.InputPins[0].State;
                            long choices=plan?.OrderChoices??0;
                            Simulator.RunSimulationStep(root,null,audio);
                            var first=(Digest(root,1),OrderMetadata(root,1),Simulator.rng.draws,Simulator.Pcg);
                            if(mode==0) immediate[t]=first;
                            else Check(first==immediate[t],$"nested first tick {padding}/{mode}/{t} {first} vs {immediate[t]}");
                            int left=5;
                            while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.rng.draws,Simulator.Pcg);
                            if(mode==0) { expected[t]=state; continue; }
                            if(t>=12)
                            {
                                Check(Simulator.OrderedChildren>ordered && state==expected[t],
                                      $"nested feedback {padding}/{mode}/{t} {state} vs {expected[t]}");
                                continue;
                            }
                            if(t==0)
                            {
                                ordered=Simulator.OrderedChildren;
                                plan=Simulator.Plan;
                                mixed=plan.Mixed;
                            }
                            maxChoices=Math.Max(maxChoices,plan.OrderChoices-choices);
                            Check(state==expected[t] && plan==Simulator.Plan && mixed!=null && mixed==plan.Mixed &&
                                  Simulator.OrderedChildren==ordered,
                                  $"nested branch {padding}/{mode}/{t} plan={plan==Simulator.Plan}/{mixed==plan.Mixed} ordered={Simulator.OrderedChildren-ordered} {state} vs {expected[t]}");
                            if(t!=11) continue;
                            Check(plan.NestedChecks==1 && plan.NestedPermutations>0 && mixed.EditedSections==4 &&
                                  mixed.EditedWires==8 && (padding==0 || !EventPlan.SparseOrder || plan.SparsePermutations>0 && maxChoices<=24),
                                  $"nested order {plan.NestedChecks}/{plan.NestedPermutations}/{mixed.EditedSections}/{mixed.EditedWires}");
                            var last=expected[t];
                            log.WriteLine($"{padding},{mixed.BurstExecuted},{mixed.EditedSections},{mixed.EditedWires},{Simulator.OrderedChildren-ordered},{plan.NestedChecks},{plan.NestedPermutations},{plan.SparsePermutations},{maxChoices},{last.hash:x16},{last.metadata:x16},{last.draws},{last.pcg}");
                        }
                    }
                }
            }
            finally { Simulator.Reset(); EventPlan.LocalEnabled=local; Simulator.Burst=burst; Simulator.Model=model; }
        }

        static void VerifyMixedSections145()
        {
            if(!EventPlan.MixedEnabled || !EventPlan.StableWires || !EventPlan.StableSections ||
               !EventPlan.StableTimers) return;
            using var log=new StreamWriter(folder+"/mixed-sections145.csv"){AutoFlush=true};
            log.WriteLine("base_ranks,burst,edits,appended,links,ordered,hash,metadata,draws,pcg");
            var model=Simulator.Model;
            bool local=EventPlan.LocalEnabled,burst=Simulator.Burst;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                var pulse=library.GetChipDescription("PULSE");
                var tri=library.GetChipDescription("3-STATE BUFFER");
                const int first=70000;
                const int width=70;
                foreach(int size in new[]{4,62,63,64,65,4096})
                {
                    var c=new Circuit();
                    var input=c.Input();
                    var result=c.Output(input);
                    var original=c.Gate("CLOCK");
                    for(int i=2;i<size;i++) c.Gate("NAND");
                    var desc=c.Description("section batches");
                    desc.Wires=Array.Empty<WireDescription>();
                    var expected=new (ulong hash,ulong metadata,long draws,uint pcg,long due)[17];
                    foreach(int mode in new[]{0,1,2})
                    {
                        Simulator.Reset(303);
                        EventPlan.LocalEnabled=mode!=0;
                        Simulator.Burst=mode==2 && burst;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        MixedPlan firstPlan=null;
                        long ordered=0;
                        int changes=0;
                        ChipDescription current=null;
                        void Change(ChipDescription part,bool add)
                        {
                            if(add) Simulator.AddSubChip(root,part,library,first,part==pulse ? new uint[]{11,0,0} : null);
                            foreach(var pin in part.InputPins)
                            {
                                var target=new PinAddress(first,pin.ID);
                                if(add) Simulator.AddConnection(root,input,target);
                                else Simulator.RemoveConnection(root,input,target);
                            }
                            var source=new PinAddress(first,part.OutputPins[0].ID);
                            if(add) Simulator.AddConnection(root,source,result);
                            else
                            {
                                Simulator.RemoveConnection(root,source,result);
                                Simulator.RemoveSubChip(root,first);
                            }
                            changes++;
                        }
                        for(int t=0;t<expected.Length;t++)
                        {
                            if(t>0 && t<=8)
                            {
                                if(current!=null) Change(current,false);
                                current=(t%4) switch { 1=>pulse,2=>clock,3=>tri,_=>nand };
                                Change(current,true);
                            }
                            if(t==9)
                            {
                                Change(current,false);
                                current=null;
                                Simulator.RemoveSubChip(root,original.PinOwnerID);
                                changes++;
                            }
                            if(t==10)
                            {
                                Simulator.AddSubChip(root,clock,library,original.PinOwnerID,null);
                                changes++;
                            }
                            if(t>=11 && t<=14)
                            {
                                for(int j=0;j<width;j++)
                                {
                                    if(t%2==1) Simulator.AddSubChip(root,nand,library,first+j,null);
                                    else Simulator.RemoveSubChip(root,first+(j*31)%width);
                                    changes++;
                                }
                            }
                            if(t==15) Change(current=pulse,true);
                            if(t==16) { Change(current,false); current=null; }
                            Simulator.ApplyModifications();
                            root.InputPins[0].State=(uint)(t&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            int left=6;
                            while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.rng.draws,Simulator.Pcg,
                                current==pulse ? root.GetSubChipFromID(first).PulseDue : -1);
                            if(mode==0) { expected[t]=state; continue; }
                            if(t==0) ordered=Simulator.OrderedChildren;
                            var mixed=Simulator.Plan.Mixed;
                            firstPlan??=mixed;
                            Check(state==expected[t] && firstPlan!=null && firstPlan==mixed &&
                                  mixed.EditedSections==changes && Simulator.OrderedChildren==ordered,
                                  $"mixed section {size}/{mode}/{t} changes={changes}/{mixed?.EditedSections} {state} vs {expected[t]}");
                            if(t==16)
                            {
                                Check(mixed.AppendedRanks==width+3,"mixed ranks not recycled");
                                log.WriteLine($"{size},{mixed.BurstExecuted},{changes},{mixed.AppendedRanks},{mixed.EditedWires},{Simulator.OrderedChildren-ordered},{state.Item1:x16},{state.Item2:x16},{state.Item3},{state.Item4}");
                            }
                        }
                    }
                }
            }
            finally { Simulator.Reset(); EventPlan.LocalEnabled=local; Simulator.Burst=burst; Simulator.Model=model; }
        }

        static void VerifyMixedWireUpdates145()
        {
            if(!EventPlan.MixedEnabled || !EventPlan.StableWires || !EventPlan.StableTimers) return;
            bool local=EventPlan.LocalEnabled,burst=Simulator.Burst;
            var model=Simulator.Model;
            using var log=new StreamWriter(folder+"/mixed-wire-updates145.csv"){AutoFlush=true};
            log.WriteLine("size,burst,edits,overflow_slots,hash,metadata,draws,pcg");
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                var nand=library.GetChipDescription("NAND");
                foreach(int size in new[]{17,129,4097})
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var b=c.Input();
                    c.Output(c.Gate("CLOCK"));
                    var targets=new PinAddress[17];
                    for(int i=0;i<size;i++)
                    {
                        var gate=c.Gate("NAND",a,b);
                        if(i<17)
                        {
                            targets[i]=new PinAddress(gate.PinOwnerID,nand.InputPins[1].ID);
                            c.Output(gate);
                        }
                    }
                    var desc=c.Description("mixed route edits");
                    var expected=new (ulong hash,ulong metadata,long draws,uint pcg)[9];
                    foreach(int mode in new[]{0,1,2})
                    {
                        Simulator.Reset(987);
                        Simulator.Burst=mode==2 && burst;
                        EventPlan.LocalEnabled=mode!=0;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        MixedPlan first=null;
                        for(int pass=0;pass<expected.Length;pass++)
                        {
                            if(pass!=0)
                            {
                                for(int i=0;i<17;i++)
                                {
                                    var target=targets[(i*7+pass)%17];
                                    if((pass&1)==1) Simulator.RemoveConnection(root,pass%4==1 ? b : a,target);
                                    else Simulator.AddConnection(root,pass%4==2 ? a : b,target);
                                }
                                Simulator.ApplyModifications();
                            }
                            root.InputPins[0].State=(uint)(pass&1);
                            root.InputPins[1].State=1-root.InputPins[0].State;
                            Simulator.RunSimulationStep(root,null,audio);
                            int left=7;
                            while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                            var state=(Digest(root,1),OrderMetadata(root,1),Simulator.rng.draws,Simulator.Pcg);
                            if(mode==0) { expected[pass]=state; continue; }
                            var mixed=Simulator.Plan.Mixed;
                            first??=mixed;
                            Check(first!=null && first==mixed && mixed.EditedWires==pass*17 &&
                                mixed.AddedSlots==(pass<2 ? 0 : 17) && state==expected[pass],
                                $"mixed update {size}/{mode}/{pass} edits={mixed?.EditedWires} {state} vs {expected[pass]}");
                            if(pass==8) log.WriteLine($"{size},{mixed.BurstExecuted},{mixed.EditedWires},{mixed.AddedSlots},{state.Item1:x16},{state.Item2:x16},{state.Item3},{state.Item4}");
                        }
                    }
                }
            }
            finally { Simulator.Reset(); EventPlan.LocalEnabled=local; Simulator.Burst=burst; Simulator.Model=model; }
        }

        static void VerifyDependencyRollback145()
        {
            var clock=library.GetChipDescription("CLOCK");
            var ram=library.GetChipDescription("dev.RAM-8");
            ChipDescription Parent(bool added)
            {
                var c=new Circuit();
                c.Output(c.Gate("CLOCK"));
                if(added) c.Gate("dev.RAM-8");
                return c.Description("memory owner");
            }
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                Simulator.Reset(991);
                Simulator.Model=model;
                var old=Parent(false);
                var lib=new ChipLibrary(new[]{old},new[]{clock,ram});
                var desc=new Circuit().Description("memory host");
                desc.SubChips=new[]{new SubChipDescription{ Name=old.Name,ID=50 }};
                var root=Simulator.BuildSimChip(desc,lib);
                var audio=new SimAudio();
                Simulator.RunSimulationStep(root,null,audio);
                var parent=root.GetSubChipFromID(50);
                var check=Simulator.Plan.CheckpointWork();
                long revision=Simulator.Revision,draws=Simulator.rng.draws;
                lib.NotifyChipSaved(Parent(true));
                void Queue()
                {
                    Simulator.AddSubChip(root,ram,lib,91,null);
                    Simulator.RefreshDependencies(root,lib,desc.SubChips);
                    Simulator.AddSubChip(root,ram,lib,92,null);
                }
                Queue();
                int faults=0;
                Simulator.EditFault=()=>
                {
                    if(++faults!=2) return;
                    // A later frame must survive rejection of the old prefix.
                    Simulator.AddSubChip(root,clock,lib,93,null);
                    throw new ApplicationException("interrupted dependency");
                };
                try { Simulator.ApplyModifications(); }
                catch(ApplicationException e) when(e.Message=="interrupted dependency") { }
                finally { Simulator.EditFault=null; }
                Check(faults==2 && Simulator.PendingEditCount==1 && Simulator.Revision==revision &&
                    Simulator.rng.draws==draws && check() && root.SubChips.Length==1 &&
                    root.GetSubChipFromID(50)==parent && parent.SubChips.Length==1,"dependency rollback "+model);
                Simulator.ApplyModifications();
                Check(root.TryGetSubChipFromID(93).success && !root.TryGetSubChipFromID(92).success,
                    "wrong prefix survived");
                var random=Simulator.rng.Fork();
                var refRam=lib.Compiler.CompileDependency(ram.Name);
                var expected=new[]{91,3,92}.Select(id=>
                    DefinitionCompiler.Instantiate(refRam,id,null,random:random).InternalState).ToArray();
                Queue();
                Simulator.ApplyModifications();
                Check(Simulator.Revision==revision+2 && Simulator.rng.draws==random.draws &&
                    root.GetSubChipFromID(91).InternalState.SequenceEqual(expected[0]) &&
                    parent.GetSubChipFromID(3).InternalState.SequenceEqual(expected[1]) &&
                    root.GetSubChipFromID(92).InternalState.SequenceEqual(expected[2]),"RAM initialization order "+model);
            }
        }

        static void VerifyLibraryDeletion145()
        {
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack;
            bool background=Array.IndexOf(Environment.GetCommandLineArgs(),"-syncEdits")<0;
            using var log=new StreamWriter(folder+"/library-deletion145.csv"){AutoFlush=true};
            log.WriteLine("padding,parents,worker,rollback,stale,branches,ui_us,worker_us,commit_us,worker_bytes,json_bytes");
            try
            {
                foreach(int padding in new[]{0,4096})
                {
                    var leafCircuit=new Circuit();
                    var signal=leafCircuit.Input();
                    leafCircuit.Output(signal);
                    var leaf=leafCircuit.Description("leaf");
                    ChipDescription Parent(string name)
                    {
                        var c=new Circuit();
                        var input=c.Input();
                        c.Wire(input,new PinAddress(9000,signal.PinOwnerID));
                        c.Output(input);
                        c.Output(input);
                        for(int i=0;i<padding;i++) c.Gate("NAND");
                        var result=c.Description(name);
                        result.SubChips=result.SubChips.Concat(new[]{new SubChipDescription{ID=9000,Name="LEAF"},
                            new SubChipDescription{ID=9001,Name=leaf.Name}}).ToArray();
                        for(int i=0;i<3;i++)
                        {
                            ref var wire=ref result.Wires[i];
                            wire.Points=new UnityEngine.Vector2[]{new(i,0),new(i+1,1),new(0,0)};
                            wire.ConnectedWireSegmentIndex=i==0 ? -1 : 1;
                            if(i==0) continue;
                            wire.ConnectionType=WireConnectionType.ToWireSource;
                            wire.ConnectedWireIndex=i-1;
                        }
                        return result;
                    }
                    var left=Parent("left");
                    var right=Parent("right");
                    var host=new Circuit().Description("unrelated");
                    var lib=new ChipLibrary(new[]{leaf,left,right,host},new[]{library.GetChipDescription("NAND")});
                    var settings=new ProjectDescription { ProjectName="isolated",DeterministicSeed=9,
                        AllCustomChipNames=lib.GetAllCustomChipNames(),
                        StarredList=new List<StarredItem>{new("leaf",false),new("leaf",true)},
                        ChipCollections=new List<ChipCollection>{new("leaf","leaf","right")} };
                    var project=new Project(settings,lib);
                    var originalIds=lib.GetChildIds(left,"NAND");
                    var dev=new DevChipInstance();
                    project.SetNewActiveDevChip(dev);
                    string dir=Path.Combine(folder,"deletion-"+padding);
                    string chips=Path.Combine(dir,"Chips");
                    Directory.CreateDirectory(chips);
                    string PathOf(ChipDescription d)=>Path.Combine(chips,d.Name+".json");
                    string manifest=Path.Combine(dir,"ProjectDescription.json");
                    string saved=Serializer.SerializeProjectDescription(settings);
                    string original=Serializer.SerializeChipDescription(left);
                    File.WriteAllText(manifest,saved);
                    File.WriteAllText(PathOf(left),original);
                    File.WriteAllText(PathOf(right),Serializer.SerializeChipDescription(right));
                    void Unchanged()
                    {
                        Check(lib.GetChipDescription("left")==left && lib.HasChip("leaf") &&
                              File.ReadAllText(PathOf(left))==original && File.ReadAllText(manifest)==saved &&
                              !Directory.EnumerateFiles(dir,"*.tmp*",SearchOption.AllDirectories).Any(),
                              "partial deletion or leaked files");
                    }
                    // A missing source fails only after all parent files and the manifest were replaced.
                    project.BeginChipDeletion("leaf",dir);
                    bool failed=false;
                    try { project.FinishChipDeletion(true); }
                    catch(IOException) { failed=true; }
                    Check(failed,"missing deletion source");
                    Unchanged();
                    File.WriteAllText(PathOf(leaf),Serializer.SerializeChipDescription(leaf));
                    project.BeginChipDeletion("leaf",dir);
                    lib.NotifyChipSaved(host);
                    bool stale=false;
                    try { project.FinishChipDeletion(true); }
                    catch(InvalidOperationException) { stale=true; }
                    Check(stale && File.Exists(PathOf(leaf)),"stale deletion");
                    Unchanged();
                    project.BeginChipDeletion("leaf",dir);
                    dev.AddNewSubChip(new SubChipInstance(library.GetChipDescription("NAND"),
                        new SubChipDescription {ID=8000,Name="NAND"}),false);
                    bool edited=false;
                    try { project.FinishChipDeletion(true); }
                    catch(InvalidOperationException) { edited=true; }
                    Check(edited && dev.ContainsPlacement("NAND") && File.Exists(PathOf(leaf)),"stale editor");
                    Unchanged();
                    project.BeginChipDeletion("leaf",dir);
                    var collection=project.description.ChipCollections.Single();
                    collection.Chips.Add("left");
                    bool regrouped=false;
                    try { project.FinishChipDeletion(true); }
                    catch(InvalidOperationException) { regrouped=true; }
                    Check(regrouped && collection.Chips.Last()=="left" && File.Exists(PathOf(leaf)),"stale collection");
                    Unchanged();
                    collection.Chips.RemoveAt(collection.Chips.Count-1);
                    int editor=System.Threading.Thread.CurrentThread.ManagedThreadId;
                    int worker=editor;
                    using var entered=new System.Threading.AutoResetEvent(false);
                    using var resume=new System.Threading.AutoResetEvent(false);
                    if(background) project.DeletionBarrier=()=>
                    {
                        worker=System.Threading.Thread.CurrentThread.ManagedThreadId;
                        entered.Set();
                        if(!resume.WaitOne(10000)) throw new TimeoutException("deletion barrier");
                    };
                    long start=Stopwatch.GetTimestamp();
                    project.BeginChipDeletion("LEAF",dir);
                    long ui=Stopwatch.GetTimestamp()-start;
                    if(background)
                    {
                        try
                        {
                            Check(entered.WaitOne(10000) && worker!=editor && !project.FinishChipDeletion(),
                                  "library update blocked the editor");
                            Unchanged();
                        }
                        finally { resume.Set(); }
                    }
                    var timeout=Stopwatch.StartNew();
                    long commit;
                    while(true)
                    {
                        start=Stopwatch.GetTimestamp();
                        if(project.FinishChipDeletion()) { commit=Stopwatch.GetTimestamp()-start; break; }
                        Check(timeout.ElapsedMilliseconds<10000,"library update timeout");
                        System.Threading.Thread.Sleep(1);
                    }
                    var current=Serializer.DeserializeProjectDescription(File.ReadAllText(manifest));
                    if(padding>0)
                        Check(ReferenceEquals(lib.GetChildIds(lib.GetChipDescription("left"),"NAND"),originalIds) &&
                              lib.GetDirectParentChips("NAND").SequenceEqual(new[]{lib.GetChipDescription("left"),lib.GetChipDescription("right")}),
                              "unchanged placement IDs rebuilt");
                    Check(!lib.HasChip(leaf.Name) && lib.GetChipDescription(host.Name)==host &&
                          lib.GetDirectParentChips("leaf").Length==0 && current.StarredList.Single().IsCollection &&
                          current.ChipCollections.Single().Chips.Single()=="right" && current.AllCustomChipNames.SequenceEqual(lib.GetAllCustomChipNames()) &&
                          File.Exists(Path.Combine(dir,"Deleted Chips","leaf.json")) && !File.Exists(PathOf(leaf)) &&
                          !Directory.EnumerateFiles(dir,"*.tmp*",SearchOption.AllDirectories).Any(),"library publication");
                    foreach(var before in new[]{left,right})
                    {
                        var disk=Serializer.DeserializeChipDescription(File.ReadAllText(PathOf(before)));
                        var main=disk.Wires[0];
                        var branch=disk.Wires[1];
                        Check(before.Wires.Length==3 && before.SubChips.Length==padding+2 && disk.SubChips.Length==padding &&
                              disk.Wires.Length==2 && main.ConnectionType==WireConnectionType.ToPins && main.ConnectedWireIndex==-1 &&
                              main.Points.SequenceEqual(before.Wires[0].Points.Take(2).Concat(before.Wires[1].Points)) &&
                              branch.ConnectedWireIndex==0 && branch.ConnectedWireSegmentIndex==3 &&
                              Serializer.SerializeChipDescription(disk)==Serializer.SerializeChipDescription(lib.GetChipDescription(before.Name)),
                              "wire branch reindex");
                        if(padding==0) Check(!DevChipInstance.LoadFromDescriptionTest(disk,lib).anyElementFailedToLoad,
                                              "deleted parent reload");
                    }
                    double us=1e6/Stopwatch.Frequency;
                    log.WriteLine($"{padding},2,{worker!=editor},{failed},{stale},2,{ui*us:F2},{project.DeletionWorkerTicks*us:F2},{commit*us:F2},{(allocationCounter?project.DeletionWorkerBytes:-1)},{project.DeletionJsonBytes}");
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; Simulator.Reset(); }
        }

        static void VerifyBackgroundDependencies145()
        {
            if(Array.IndexOf(Environment.GetCommandLineArgs(),"-syncEdits")>=0) return;
            using var log=new StreamWriter(folder+"/dependency-worker145.csv"){AutoFlush=true};
            log.WriteLine("model,padding,placements,removed,revision_delta,ui_us,worker_us,commit_us");
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack;
            var nand=library.GetChipDescription("NAND");
            var clock=library.GetChipDescription("CLOCK");
            var memory=library.GetChipDescription("dev.RAM-8");
            var inner=new Circuit();
            inner.Output(inner.Gate("NAND"));
            var leaf=inner.Description("removed child");
            ChipDescription Parent()
            {
                var c=new Circuit();
                c.Output(c.Gate("CLOCK"));
                var d=c.Description("dependent");
                d.SubChips=d.SubChips.Append(new SubChipDescription {ID=300,Name=leaf.Name}).ToArray();
                return d;
            }
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int padding in new[]{0,4096})
                {
                    var parent=Parent();
                    var circuit=new Circuit();
                    var ram=circuit.Gate("dev.RAM-8");
                    circuit.Output(new PinAddress(5010,parent.OutputPins[0].ID));
                    for(int i=0;i<padding;i++) circuit.Gate("NAND");
                    var host=circuit.Description("dependency worker");
                    foreach(int id in new[]{5010,5011})
                        host.SubChips=host.SubChips.Append(new SubChipDescription { ID=id,Name=parent.Name }).ToArray();
                    for(int i=0;i<host.Wires.Length;i++) host.Wires[i].Points=new UnityEngine.Vector2[2];
                    var lib=new ChipLibrary(new[]{host,parent,leaf},new[]{clock,memory,nand});
                    var settings=new ProjectDescription {ProjectName="MainTest",Propagation=model,
                        Prefs_SimPaused=true,DeterministicSeed=217,StarredList=new(),ChipCollections=new(),
                        AllCustomChipNames=lib.GetAllCustomChipNames()};
                    string dir=Path.Combine(folder,$"dependency-{model}-{padding}");
                    Directory.CreateDirectory(Path.Combine(dir,"Chips"));
                    foreach(var chip in new[]{leaf,parent})
                        File.WriteAllText(Path.Combine(dir,"Chips",chip.Name+".json"),Serializer.SerializeChipDescription(chip));
                    File.WriteAllText(Path.Combine(dir,"ProjectDescription.json"),Serializer.SerializeProjectDescription(settings));
                    var project=new Project(settings,lib){audioState=new AudioState()};
                    lib.CacheDirectory=null;
                    lib.InvalidatePlans();
                    Simulator.Model=model;
                    var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(host,lib);
                    Check(!failed,"dependency worker load");
                    var root=Simulator.BuildSimChip(host,lib);
                    dev.SetSimChip(root);
                    project.SetNewActiveDevChip(dev);
                    Simulator.Prepare(root);
                    var plan=Simulator.Plan;
                    var data=root.GetSubChipFromID(ram.PinOwnerID).InternalState;
                    var retained=root.GetSubChipFromID(5010);
                    long revision=Simulator.Revision;
                    using var started=new System.Threading.AutoResetEvent(false);
                    using var resume=new System.Threading.AutoResetEvent(false);
                    int editor=System.Threading.Thread.CurrentThread.ManagedThreadId;
                    int worker=editor;
                    bool held=true;
                    // Stop after the actual relink, before the commit. A UI frame
                    // must be able to add another command without a partial view.
                    int faults=0;
                    Simulator.EditFault=()=>
                    {
                        if(++faults!=2) return;
                        worker=System.Threading.Thread.CurrentThread.ManagedThreadId;
                        held=System.Threading.Monitor.IsEntered(project.Boundary);
                        started.Set();
                        if(!resume.WaitOne(10000)) throw new TimeoutException("dependency release");
                    };
                    long ui=0;
                    using(project.EnterFrame())
                    {
                        project.StartSimulation();
                        dev.AddNewSubChip(new SubChipInstance(nand,new SubChipDescription {ID=6000,Name=nand.Name}),false);
                        var affected=project.AffectedPlacements(dev,leaf.Name);
                        Check(affected.Length==2 && affected[0].ID==5010 && affected[1].ID==5011,"placement index");
                        long begin=Stopwatch.GetTimestamp();
                        project.BeginChipDeletion(leaf.Name,dir);
                        ui=Stopwatch.GetTimestamp()-begin;
                        var limit=Stopwatch.StartNew();
                        while(true)
                        {
                            begin=Stopwatch.GetTimestamp();
                            if(project.FinishChipDeletion()) { ui+=Stopwatch.GetTimestamp()-begin; break; }
                            Check(limit.ElapsedMilliseconds<10000,"parent file preparation");
                            System.Threading.Thread.Sleep(1);
                        }
                        dev.AddNewSubChip(new SubChipInstance(nand,new SubChipDescription {ID=6001,Name=nand.Name}),false);
                    }
                    try
                    {
                        Check(started.WaitOne(10000),"dependency not prepared "+project.Diagnostic);
                        using(project.EnterFrame(true))
                        {
                            Check(worker!=editor && !held && Simulator.Revision==revision && dev.PublishedRevision==0,
                                "definition on editor thread or early commit");
                            dev.AddNewSubChip(new SubChipInstance(nand,new SubChipDescription {ID=6002,Name=nand.Name}),false);
                        }
                        resume.Set();
                        using(project.EnterFrame())
                        {
                            Check(project.Diagnostic==null && plan==Simulator.Plan && Simulator.Revision==revision+1 &&
                                project.MergedEditBatches==1 && plan.RelinkedRemovals==2 && project.CompletedTick==0 &&
                                root.GetSubChipFromID(5010)==retained && !retained.TryGetSubChipFromID(300).success &&
                                !root.GetSubChipFromID(5011).TryGetSubChipFromID(300).success &&
                                root.GetSubChipFromID(ram.PinOwnerID).InternalState==data &&
                                Enumerable.Range(6000,3).All(id=>root.TryGetSubChipFromID(id).success),
                                "merged definition failed "+project.Diagnostic);
                            double us=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{model},{padding},2,{plan.RelinkedRemovals},{Simulator.Revision-revision},{ui*us:F2},{project.EditPreparationTicks*us:F2},{project.EditCommitTicks*us:F2}");
                            project.advanceSingleSimStep=true;
                        }
                        var timeout=Stopwatch.StartNew();
                        while(true)
                        {
                            using(project.EnterFrame())
                            {
                                Check(project.Diagnostic==null && timeout.ElapsedMilliseconds<10000,"dependency step "+project.Diagnostic);
                                if(project.CompletedTick==1)
                                {
                                    Check(dev.PublishedRevision==revision+1 && plan==Simulator.Plan,"dependency view");
                                    break;
                                }
                            }
                            System.Threading.Thread.Sleep(1);
                        }
                    }
                    finally { resume.Set(); Simulator.EditFault=null; project.NotifyExit(); }
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; }
        }

        static void VerifyBackgroundEdits145()
        {
            if(Array.IndexOf(Environment.GetCommandLineArgs(),"-syncEdits")>=0) return;
            using var phases=new StreamWriter(folder+"/edit-phases145.csv"){AutoFlush=true};
            phases.WriteLine("model,ui_us,worker_us,commit_us,view_us,worker_bytes,batches,input_frames");
            var previous=Project.ActiveProject;
            bool pack=Simulator.Pack;
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var nand=library.GetChipDescription("NAND");
                    var clock=library.GetChipDescription("CLOCK");
                    var c=new Circuit();
                    c.Output(c.Gate("CLOCK"));
                    c.Output(c.Input());
                    var desc=c.Description("edit barrier");
                    var lib=new ChipLibrary(new[]{desc},new[]{nand,clock});
                    var settings=new ProjectDescription {ProjectName="MainTest",Propagation=model,
                        Prefs_SimPaused=true,DeterministicSeed=517};
                    var project=new Project(settings,lib){audioState=new AudioState()};
                    lib.CacheDirectory=null;
                    lib.InvalidatePlans();
                    Simulator.Model=model;
                    var dev=new DevChipInstance();
                    var input=new DevPinInstance(desc.InputPins[0],true);
                    dev.AddNewDevPin(input,true);
                    dev.SetSimChip(Simulator.BuildSimChip(desc,lib));
                    project.SetNewActiveDevChip(dev);
                    Simulator.Prepare(dev.SimChip);
                    var plan=Simulator.Plan;
                    using var started=new System.Threading.AutoResetEvent(false);
                    using var resume=new System.Threading.AutoResetEvent(false);
                    project.EditBarrier=()=>
                    {
                        started.Set();
                        if(!resume.WaitOne(10000)) throw new TimeoutException("edit release");
                    };
                    var child=new SubChipInstance(nand,new SubChipDescription{Name=nand.Name,ID=9001});
                    dev.AddNewSubChip(child,false);
                    long revision=Simulator.Revision;
                    project.StartSimulation();
                    try
                    {
                        Check(started.WaitOne(10000),"first edit not started");
                        long ui=Stopwatch.GetTimestamp();
                        using(project.EnterFrame(true))
                        {
                            input.Pin.PlayerInputState=1;
                            dev.DeleteSubChip(child);
                            dev.AddNewSubChip(new SubChipInstance(clock,new SubChipDescription{Name=clock.Name,ID=9001}),false);
                        }
                        ui=Stopwatch.GetTimestamp()-ui;
                        resume.Set();
                        Check(started.WaitOne(10000),"superseding edit not started");
                        using(project.EnterFrame(true))
                            Check(Simulator.Revision==revision && dev.PublishedRevision==0 && project.CompletedTick==0,"partial edit published");
                        resume.Set();
                        var watch=Stopwatch.StartNew();
                        bool stepped=false;
                        while(true)
                        {
                            using(project.EnterFrame())
                            {
                                if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                                if(!stepped && dev.PublishedRevision==Simulator.Revision)
                                {
                                    Check(Simulator.Revision==revision+1 && project.MergedInputFrames==1 &&
                                        project.MergedEditBatches==1 && Simulator.simulationFrame==0 &&
                                        dev.SimChip.GetSubChipFromID(9001).ChipType==ChipType.Clock,
                                        $"stale paused view {model}, revisions {revision}/{Simulator.Revision}, inputs {project.MergedInputFrames}, batches {project.MergedEditBatches}, tick {Simulator.simulationFrame}");
                                    double us=1e6/Stopwatch.Frequency;
                                    Check(project.EditPreparationTicks>0 && project.EditViewTicks>0,"unmeasured edit");
                                    phases.WriteLine($"{model},{ui*us:F2},{project.EditPreparationTicks*us:F2},{project.EditCommitTicks*us:F2},{project.EditViewTicks*us:F2},{(allocationCounter?project.EditWorkerBytes:-1)},{project.MergedEditBatches+1},{project.MergedInputFrames}");
                                    project.advanceSingleSimStep=stepped=true;
                                }
                                if(project.CompletedTick==1)
                                {
                                    Check(stepped && plan==Simulator.Plan && dev.SimChip.OutputPins[1].State==1,
                                        "worker lost a pending input or replaced local plan");
                                    break;
                                }
                            }
                            Check(watch.ElapsedMilliseconds<10000,"edit publication timeout");
                            System.Threading.Thread.Sleep(1);
                        }
                    }
                    finally { resume.Set(); project.NotifyExit(); }
                }
            }
            finally { Project.ActiveProject=previous; Simulator.Pack=pack; }
        }

        static void VerifyOrderedTimers145()
        {
            using(var small=new Calendar(65))
            using(var large=new Calendar(128))
            using(var ready=new Tree64(new Tree64Layout(128)))
            {
                small.Schedule(1,5,2);
                small.Schedule(3,7,1);
                small.Schedule(64,7,4);
                small.CopyActiveTo(large);
                large.RemoveAndMoveLast(1,64);
                var generations=new uint[128];
                generations[1]=4;
                generations[3]=1;
                large.Wake(5,ready,null,generations);
                Check(ready.Empty && large.Count==2 && small.Count==3,"timer relocation");
                large.Wake(7,ready,null,generations);
                Check(ready.FirstRank()==1 && ready.Unmark(1) && ready.Unmark(3) && ready.Empty && large.Count==0,
                    "equal deadlines after growth");
            }
            using var log=new StreamWriter(folder+"/ordered-timers145.csv"){AutoFlush=true};
            log.WriteLine("size,mode,tick,frame,period,changes,retained,ordered,executed,scheduled,wakes,deadlines,draws,pcg,hash,metadata,apply_us,total_us");
            var model=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            bool local=EventPlan.LocalEnabled,timers=EventPlan.StableTimers,sections=EventPlan.StableSections;
            bool wires=EventPlan.StableWires,branches=EventPlan.BranchWires;
            bool native=Simulator.Native,tables=Simulator.UseTables;
            try
            {
                Simulator.Model=PropagationModel.SimpleDLS;
                Simulator.Native=Simulator.UseTables=false;
                EventPlan.StableWires=EventPlan.BranchWires=EventPlan.StableSections=true;
                var nand=library.GetChipDescription("NAND");
                var clock=library.GetChipDescription("CLOCK");
                var pulse=library.GetChipDescription("PULSE");
                const int id=987654;
                foreach(int n in new[]{4,61,62,63,64,129,513,4097})
                {
                    var c=new Circuit();
                    var x=c.Input();
                    var y=c.Input();
                    var first=c.Gate("CLOCK");
                    var second=c.Gate("PULSE",x);
                    c.Output(first);
                    c.Output(second);
                    c.Output(c.Gate("NAND",first,second));
                    for(int i=3;i<n;i++) c.Gate("NAND");
                    var desc=c.Description("ordered timers");
                    desc.SubChips[1].InternalData=new uint[]{6,0,0};
                    var expected=new (ulong hash,ulong metadata,ulong deadlines,uint pcg,long draws)[70];
                    for(int mode=0;mode<3;mode++)
                    {
                        Simulator.Reset(771);
                        Simulator.stepsPerClockTransition=4;
                        EventPlan.LocalEnabled=mode!=0;
                        EventPlan.StableTimers=mode==2;
                        var root=Simulator.BuildSimChip(desc,library);
                        var audio=new SimAudio();
                        var owners=new Dictionary<SimChip,long>();
                        int changes=0;
                        void Add(int key,ChipDescription chip,uint duration=0)
                        {
                            changes++;
                            Simulator.AddSubChip(root,chip,library,key,chip==pulse ? new[]{duration,0u,0u} : null);
                            if(chip==pulse) Simulator.AddConnection(root,y,new PinAddress(key,pulse.InputPins[0].ID));
                        }
                        void Drop(int key,bool wired=false)
                        {
                            changes++;
                            if(wired) Simulator.RemoveConnection(root,y,new PinAddress(key,pulse.InputPins[0].ID));
                            Simulator.RemoveSubChip(root,key);
                        }
                        for(int t=0;t<expected.Length;t++)
                        {
                            var prior=Simulator.Plan;
                            long before=Simulator.OrderedChildren,executed=prior?.Executed??0;
                            long kept=prior?.RetainedSections??0,wakes=prior?.OrderedTimerWakes??0;
                            int capacity=prior?.OrderedCapacity??0;
                            Func<bool> retained=mode==2 ? prior?.CaptureSchedule() : null;
                            changes=0;
                            if(t>=18 && t<50)
                            {
                                if(t%2==0) Add(id,nand); else Drop(id);
                            }
                            switch(t)
                            {
                                case 2: Add(id,nand); break; // Grow with CLOCK and PULSE pending.
                                case 3: Add(id+1,clock); break;
                                case 4: Drop(id); break; // Move the scheduled clock.
                                case 5: Add(id+2,pulse,10); break;
                                case 6: Drop(id+1); break; // Replace a clock with a live pulse.
                                case 7: Drop(id+2,true); Add(id+2,clock); break;
                                case 8: Add(id,nand); break;
                                case 9: Add(id+1,pulse,6); break;
                                case 10: Drop(id); break;
                                case 11: Drop(id+2); Add(id+2,nand); break; // Remove on the due tick.
                                case 12: Drop(id+2); Add(id+2,clock); break;
                                case 14: Drop(id+2); break;
                                case 15: Add(id+2,nand); break;
                                case 16: Drop(id+2); break;
                                case 17: Drop(id+1,true); break;
                                case 21: Simulator.stepsPerClockTransition=0; break;
                                case 27: Simulator.stepsPerClockTransition=3; break;
                                case 34: Simulator.stepsPerClockTransition=5; break;
                                case 50: Add(id,clock); break;
                                case 51: Add(id+1,clock); break;
                                case 52: Drop(id); break; // Equal deadlines.
                                case 53: Drop(id+1); break;
                                case 61: Add(id,nand); break;
                                case 62: Drop(id); break;
                            }
                            root.InputPins[0].State=t%7 is 1 or 2 or 3 ? 1u : 0u;
                            root.InputPins[1].State=1;
                            long start=Stopwatch.GetTimestamp();
                            Simulator.ApplyModifications();
                            long applied=Stopwatch.GetTimestamp();
                            int due=0;
                            if(mode==2 && prior!=null)
                            {
                                Check(retained(),"replaced timer storage");
                                int active=0;
                                foreach(var child in root.SubChips)
                                {
                                    if(child.ChipType is not (ChipType.Clock or ChipType.Pulse)) continue;
                                    if(!owners.TryGetValue(child,out long deadline)) deadline=-1;
                                    Check(prior.OrderedDeadline(child)==deadline,$"timer owner {n}/{t}/{child.ID}");
                                    if(deadline<0) continue;
                                    active++;
                                    if(deadline<=Simulator.simulationFrame+1) due++;
                                }
                                Check(active==prior.OrderedTimerCount,"orphaned timer");
                            }
                            // Exclude the owner audit from both timing columns.
                            long run=Stopwatch.GetTimestamp();
                            if(t==60)
                            {
                                int left=4;
                                while(left>0) left-=Simulator.RunBatch(root,null,audio,left);
                            }
                            else Simulator.RunSimulationStep(root,null,audio);
                            long end=Stopwatch.GetTimestamp();
                            var plan=Simulator.Plan;
                            long ordered=Simulator.OrderedChildren-before;
                            executed=plan.Executed-(prior==plan ? executed : 0);
                            wakes=plan.OrderedTimerWakes-(prior==plan ? wakes : 0);
                            kept=plan.RetainedSections-(prior==plan ? kept : 0);
                            long frame=Simulator.simulationFrame;
                            int step=Simulator.stepsPerClockTransition;
                            if(mode!=0 && t>0) Check(prior==plan,"replaced timer plan");
                            if(mode==2 && t>0)
                            {
                                Check(kept==changes && ordered==0,$"timer fallback {n}/{t}");
                                if(t!=60) Check(wakes==due,$"missed timer {n}/{t}");
                            }
                            Simulator.RestoreViews();
                            owners.Clear();
                            ulong deadlines=1;
                            foreach(var child in root.SubChips)
                            {
                                if(child.ChipType is not (ChipType.Clock or ChipType.Pulse)) continue;
                                long deadline=child.ChipType==ChipType.Pulse ? child.PulseDue :
                                    step==0 ? -1 : (frame/step+1)*step;
                                deadlines=(deadlines^(uint)child.ID)*1099511628211UL;
                                deadlines=(deadlines^(ulong)deadline)*1099511628211UL;
                                if(mode!=2) continue;
                                // Ordered startup and packed batches defer calendar
                                // construction until the next event tick.
                                long actual=plan.OrderedDeadline(child);
                                if(t!=60) Check(actual==(t==0 ? -1 : deadline),$"timer deadline {n}/{t}/{child.ID}");
                                if(actual>=0) owners.Add(child,actual);
                            }
                            if(mode==2) Check(owners.Count==plan.OrderedTimerCount,"extra timer after tick");
                            var state=(Digest(root,1),OrderMetadata(root,1),deadlines,Simulator.Pcg,Simulator.rng.draws);
                            if(mode==0) expected[t]=state;
                            else Check(state==expected[t],$"ordered timer state {n}/{mode}/{t}");
                            double us=1e6/Stopwatch.Frequency;
                            log.WriteLine($"{n},{mode},{t},{frame},{step},{changes},{kept},{ordered},{executed},{plan.OrderedTimerCount},{wakes},{deadlines:x16},{Simulator.rng.draws},{Simulator.Pcg},{state.Item1:x16},{state.Item2:x16},{(applied-start)*us:F2},{(applied-start+end-run)*us:F2}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.stepsPerClockTransition=period;
                Simulator.Model=model;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                EventPlan.LocalEnabled=local;
                EventPlan.StableSections=sections;
                EventPlan.StableTimers=timers;
                EventPlan.StableWires=wires;
                EventPlan.BranchWires=branches;
            }
        }

        static void VerifySections145(bool saved)
        {
            using var log=new StreamWriter(folder+(saved ? "/sections-saved145.csv" : "/sections145.csv")){AutoFlush=true};
            log.WriteLine("model,size,local,tick,ops,reused,added,removed,edit_us,hash,apply_us,touched");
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
                // The snapshot clones descriptions. Preserve the original
                // detached-input benchmark and measure a saved definition too.
                if(saved) sub=lib.GetChipDescription(sub.Name);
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
                        Func<bool> retained=null;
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
                            long applied=Stopwatch.GetTimestamp();
                            root.InputPins[0].State=(uint)(i/3&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                            var plan=Simulator.Plan;
                            ulong hash=Digest(root,31)^Simulator.Pcg;
                            if(!enabled) hashes[i]=hash;
                            else Check(hashes[i]==hash && (i==0 || plan==prior),$"section mismatch {model} n={n} tick={i} local={plan==prior}");
                            if(enabled && model==PropagationModel.Snapshot)
                            {
                                retained??=plan.CaptureSchedule();
                                Check(retained() && (i<3 || plan.SectionOpsTouched==6),"snapshot touched unrelated operations");
                            }
                            if(enabled && model==PropagationModel.SimpleDLS && i>=3)
                            {
                                retained??=plan.CaptureSchedule(checkCode:false);
                                Check(retained(),"SimpleDLS replaced reusable queue storage");
                            }
                            if(phase is 3 or 13)
                                log.WriteLine($"{model},{n},{enabled},{i},{plan.Count},{plan.LastReused},{plan.SectionsAdded},{plan.SectionsRemoved},{us:F2},{hash:x16},{(applied-start)*1e6/Stopwatch.Frequency:F2},{plan.SectionOpsTouched}");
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

        static void VerifySlotImages145()
        {
            using var log=new StreamWriter(folder+"/lut-slots145.csv"){AutoFlush=true};
            log.WriteLine("trial,tick,model,slots,bindings,routes,hash,inner");
            bool slots=DefinitionCompiler.SlotTables,previous=DefinitionCompiler.DirectImages,tables=Simulator.UseTables;
            var model=Simulator.Model;
            try
            {
                DefinitionCompiler.DirectImages=Simulator.UseTables=true;
                var c=new Circuit();
                var x=c.Input();
                var y=c.Input();
                var z=c.Gate("3-STATE BUFFER",x,y);
                var inv=c.Gate("NOT",x);
                var nibble=c.Gate("1-4BIT",x,y,z,inv);
                var octet=c.Gate("4-8BIT",nibble,nibble);
                c.Output(c.Gate("BUS-1",c.Gate("4-1BIT",c.Gate("8-4BIT",octet))));
                c.Output(c.Gate("8-1BIT",c.Gate("1-8BIT",z,x,y,inv,x,x,y,z)));
                c.Output(nibble,PinBitCount.Bit4);
                c.Output(y);
                var island=c.Description("indexed LUT");
                var lib=library.Snapshot(island);
                foreach(var sub in island.SubChips) lib.NotifyChipSaved(library.GetChipDescription(sub.Name));
                lib.NotifyChipSaved(library.GetChipDescription("NAND"));
                lib.NotifyChipSaved(library.GetChipDescription("CLOCK"));
                lib.CacheDirectory=Path.Combine(folder,"scratch","slots");
                var host=new Circuit();
                host.Output(host.Gate("CLOCK"));
                var children=new[]{901,902};
                foreach(int id in children)
                {
                    foreach(var pin in island.InputPins) host.Wire(host.Input(),new PinAddress(id,pin.ID));
                    foreach(var pin in island.OutputPins) host.Output(new PinAddress(id,pin.ID),pin.BitCount);
                }
                var desc=host.Description("slot host");
                desc.SubChips=desc.SubChips.Concat(children.Select(id=>new SubChipDescription{ID=id,Name=island.Name})).ToArray();
                lib.NotifyChipSaved(desc);
                var audio=new SimAudio();
                var expected=new ulong[129];
                var views=new ulong[129];
                var firstView=new string[129];
                static string Dump(SimChip node)
                {
                    var pins=node.InputPins.Concat(node.OutputPins).Select(p=>$"{node.ID}/{p.ID}={p.State:x}:{p.latestSourceID}:{p.latestSourceParentChipID}");
                    return string.Join(" ",pins.Concat(node.SubChips.OrderBy(c=>c.ID).Select(Dump)));
                }
                static ulong Pins(SimChip node,ulong hash)
                {
                    foreach(var p in node.InputPins) hash=PinHash(hash,p);
                    foreach(var p in node.OutputPins) hash=PinHash(hash,p);
                    foreach(var sub in node.SubChips.OrderBy(v=>v.ID)) hash=Pins(sub,hash);
                    return hash;
                }
                for(int trial=0;trial<4;trial++)
                {
                    Simulator.Reset(1245);
                    Simulator.Model=PropagationModel.SimpleDLS;
                    DefinitionCompiler.SlotTables=trial>0;
                    if(trial!=2) lib.InvalidatePlans();
                    lib.Compiler.UseImages=true;
                    var def=lib.Compiler.Compile(lib.GetChipDescription(desc.Name));
                    long bound=DefinitionCompiler.InstanceBindings,wired=DefinitionCompiler.RouteBindings;
                    var root=DefinitionCompiler.OpenRoot(def,Simulator.rng,null);
                    Simulator.Prepare(root);
                    var nodes=children.Select(id=>root.GetSubChipFromID(id)).ToArray();
                    Check(nodes.All(n=>n.SlotView==(trial>0) && n.Template.Table?.zPolicy=="fallback"),"slot selection");
                    for(int t=0;t<expected.Length;t++)
                    {
                        if(t==81) Simulator.Model=PropagationModel.Snapshot;
                        if(t==109) Simulator.Model=PropagationModel.SimpleDLS;
                        for(int i=0;i<root.InputPins.Length;i++)
                            root.InputPins[i].State=(uint)((t+i)%5) switch { 0=>0xffff0000u,1=>0x10001u,2=>0u,_=>1u };
                        Simulator.RunSimulationStep(root,null,audio);
                        ulong hash=Simulator.Pcg,inner=0;
                        foreach(var p in root.OutputPins) hash=PinHash(hash,p);
                        if(trial==0) expected[t]=hash;
                        else Check(hash==expected[t],$"LUT slot output {trial}/{t}");
                        if(trial!=3 || t>=81)
                        {
                            foreach(var node in nodes)
                            {
                                Simulator.Plan.RestoreVisible(node);
                                node.IndexView();
                                Simulator.Plan.RestoreVisible(node.GetSubChipFromID(inv.PinOwnerID));
                                inner=Pins(node,inner);
                            }
                            if(trial==0)
                            {
                                views[t]=inner;
                                firstView[t]=string.Join(" ",nodes.Select(Dump));
                            }
                            else if(views[t]!=inner)
                            {
                                var a=firstView[t].Split(' ');
                                var b=string.Join(" ",nodes.Select(Dump)).Split(' ');
                                var diff=a.Zip(b,(x,y)=>x==y ? null : x+" vs "+y).FirstOrDefault(s=>s!=null);
                                Check(false,$"LUT visible pin {trial}/{t} {diff}");
                            }
                        }
                        else Check(nodes.All(n=>n.SubChips.Length==0),"LUT view allocated eagerly");
                        long links=DefinitionCompiler.RouteBindings-wired,instances=DefinitionCompiler.InstanceBindings-bound;
                        if(t<81 && trial!=0) Check(instances==2 && links==desc.Wires.Length,"bound LUT internals");
                        log.WriteLine($"{trial},{t},{Simulator.Model},{nodes[0].SlotView},{instances},{links},{hash:x16},{inner:x16}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.UseTables=tables;
                DefinitionCompiler.DirectImages=previous;
                DefinitionCompiler.SlotTables=slots;
            }
        }

        static void VerifyMixedImages145()
        {
            using var log=new StreamWriter(folder+"/islands145.csv"){AutoFlush=true};
            log.WriteLine("trial,direct,tick,model,bindings,routes,hash");
            bool previous=DefinitionCompiler.DirectImages, native=Simulator.Native, tables=Simulator.UseTables;
            var model=Simulator.Model;
            try
            {
                Simulator.Native=Simulator.UseTables=true;
                var bank=new Circuit();
                for(int i=0;i<10;i++) bank.Output(bank.Gate("NAND",bank.Input(),bank.Input()));
                bank.Output(bank.Input());
                var island=bank.Description("native island");
                var lib=library.Snapshot(island);
                lib.NotifyChipSaved(library.GetChipDescription("CLOCK"));
                lib.CacheDirectory=Path.Combine(folder,"scratch","islands");
                var host=new Circuit();
                var clock=host.Gate("CLOCK");
                host.Output(clock);
                var children=new[]{900,901};
                foreach(int id in children)
                {
                    for(int i=0;i<island.InputPins.Length;i++)
                        host.Wire(i==0 ? clock : host.Input(),new PinAddress(id,island.InputPins[i].ID));
                    foreach(var pin in island.OutputPins) host.Output(new PinAddress(id,pin.ID));
                }
                var desc=host.Description("mixed image host");
                desc.SubChips=desc.SubChips.Concat(children.Select(id=>new SubChipDescription{ID=id,Name=island.Name})).ToArray();
                lib.NotifyChipSaved(desc);
                var audio=new SimAudio();
                var expected=new ulong[128];
                var views=new ulong[67];
                long baseBindings=0,baseRoutes=0;
                for(int trial=0;trial<4;trial++)
                {
                    Simulator.Reset(145);
                    Simulator.Model=PropagationModel.SimpleDLS;
                    DefinitionCompiler.DirectImages=trial!=0;
                    if(trial!=2) lib.InvalidatePlans();
                    lib.Compiler.UseImages=true;
                    var def=lib.Compiler.Compile(lib.GetChipDescription(desc.Name));
                    long bindings=DefinitionCompiler.InstanceBindings,routes=DefinitionCompiler.RouteBindings;
                    var root=DefinitionCompiler.OpenRoot(def,Simulator.rng,null);
                    root.IndexView();
                    Simulator.Prepare(root);
                    var nodes=children.Select(id=>root.GetSubChipFromID(id)).ToArray();
                    bool direct=nodes.All(c=>c.ImageView);
                    Check(direct==(trial>0),"nested direct image selection");
                    if(!direct)
                    {
                        baseBindings=DefinitionCompiler.InstanceBindings-bindings;
                        baseRoutes=DefinitionCompiler.RouteBindings-routes;
                    }
                    for(int t=0;t<expected.Length;t++)
                    {
                        if(t==67) Simulator.Model=PropagationModel.Snapshot;
                        if(t==95) Simulator.Model=PropagationModel.SimpleDLS;
                        for(int i=0;i<root.InputPins.Length;i++)
                            root.InputPins[i].State=(t+i)%13==0 ? 0xffff0000u : (uint)((t/3+i)&1);
                        Simulator.RunSimulationStep(root,null,audio);
                        ulong hash=Simulator.Pcg;
                        foreach(var p in root.OutputPins) hash=PinHash(hash,p);
                        foreach(var node in nodes)
                        {
                            // Leave both subtrees entirely unopened until the
                            // last trial changes model. Earlier trials verify
                            // the projection at the very first ordered tick.
                            if(trial!=3 || t>=67) Simulator.Plan.RestoreVisible(node);
                            else Check(node.SubChips.Length==0,"eager island projection");
                            foreach(var p in node.OutputPins) hash=PinHash(hash,p);
                            if(t>=67) foreach(var gate in node.SubChips.OrderBy(c=>c.ID))
                                hash=Digest(gate,hash);
                        }
                        if(trial<3 && t<67)
                        {
                            ulong inner=hash;
                            foreach(var node in nodes)
                            foreach(var gate in node.SubChips.OrderBy(c=>c.ID)) inner=Digest(gate,inner);
                            if(trial==0) views[t]=inner;
                            else Check(views[t]==inner,"nested gate projection changed");
                        }
                        if(trial==0) expected[t]=hash;
                        else Check(hash==expected[t],$"island visibility {trial} {t} {hash:x16} vs {expected[t]:x16}");
                        long bound=DefinitionCompiler.InstanceBindings-bindings,wired=DefinitionCompiler.RouteBindings-routes;
                        if(direct && t<67)
                            // Connect counts both the host and the separate CLOCK primitive.
                            Check(bound==2 && wired==desc.Wires.Length && bound<baseBindings && wired<baseRoutes,
                                $"late binding inside native island {bound}/{wired} at tick {t}");
                        if(t==67) Check(nodes.All(c=>!c.ImageView),"Snapshot needs materialized islands");
                        log.WriteLine($"{trial},{direct},{t},{Simulator.Model},{bound},{wired},{hash:x16}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                DefinitionCompiler.DirectImages=previous;
                Simulator.Native=native;
                Simulator.UseTables=tables;
                Simulator.Model=model;
            }
        }

        static void VerifyRegionJournal145()
        {
            using var log=new StreamWriter(folder+"/region145.csv"){AutoFlush=true};
            log.WriteLine("model,trial,tick,hash");
            var model=Simulator.Model;
            bool tables=Simulator.UseTables;
            try
            {
                Simulator.UseTables=true;
                var audio=new SimAudio();
                var circuit=new Circuit();
                var x=circuit.Input();
                circuit.Output(circuit.Gate("NAND",x,x));
                var desc=circuit.Description("journal lut");
                foreach(var mode in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new ulong[96];
                    for(int trial=0;trial<2;trial++)
                    {
                        Simulator.Reset(145);
                        Simulator.Model=mode;
                        var root=Simulator.BuildSimChip(desc,library);
                        Simulator.Prepare(root);
                        for(int t=0;t<expected.Length;t++)
                        {
                            var region=root.Region;
                            Check(region!=null,"missing journal LUT");
                            if(trial==1 && (t<4 || t%7==0))
                            {
                                var data=Newtonsoft.Json.Linq.JObject.FromObject(region.Checkpoint());
                                region.Invalidate();
                                region.Load(data);
                                Check(Newtonsoft.Json.Linq.JToken.DeepEquals(data,
                                    Newtonsoft.Json.Linq.JObject.FromObject(region.Checkpoint())),"LUT journal changed");
                            }
                            root.InputPins[0].State=t%6==0 ? 0xffff0000u : (uint)(t/2&1);
                            Simulator.RunSimulationStep(root,null,audio);
                            Simulator.RestoreViews();
                            ulong hash=Digest(root,Simulator.Pcg);
                            if(trial==0) expected[t]=hash;
                            else Check(expected[t]==hash,"journal LUT diverged");
                            log.WriteLine($"{mode},{trial},{t},{hash:x16}");
                        }
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=model;
                Simulator.UseTables=tables;
            }
        }

        static void VerifyExtensions145()
        {
            using var log=new StreamWriter(folder+"/extensions145.csv"){AutoFlush=true};
            log.WriteLine("model,contract,path,opening,ticks,calls,mixed_calls,hash,fault_calls,blocked_retries");
            var savedModel=Simulator.Model;
            bool dense=Simulator.DenseReference, mixed=EventPlan.MixedEnabled, burst=Simulator.Burst;
            try
            {
                var circuit=new Circuit();
                var source=circuit.Input();
                foreach(int id in new[]{8001,8002})
                {
                    circuit.Wire(source,new PinAddress(id,1));
                    circuit.Output(new PinAddress(id,2));
                }
                var desc=circuit.Description("extension host");
                var lib=library.Snapshot(desc);
                lib.CacheDirectory=null;
                var fn=new ChipDescription { Name="extension probe",ChipType=(ChipType)9145,
                    InputPins=new[]{new PinDescription{ID=1,BitCount=PinBitCount.Bit1}},
                    OutputPins=new[]{new PinDescription{ID=2,BitCount=PinBitCount.Bit1}},
                    SubChips=Array.Empty<SubChipDescription>(),Wires=Array.Empty<WireDescription>() };
                lib.NotifyChipSaved(fn);
                desc.SubChips=new[]{8001,8002}.Select(id=>new SubChipDescription
                    {Name=fn.Name,ID=id,InternalData=new uint[]{(uint)(id-8000),0}}).ToArray();
                var audio=new SimAudio();
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(string contract in new[]{"unknown","invalid","observed","delay","random"})
                {
                    var calls=new List<(long tick,int id,uint input,uint state,uint output)>();
                    bool fail=false;
                    uint external=0;
                    void Invoke(SimChip chip,long tick)
                    {
                        uint x=chip.InputPins[0].State;
                        uint count=++chip.InternalState[0];
                        if(tick%7==0) chip.InternalState[1]=(x^external^count)&1;
                        uint value=chip.InternalState[1];
                        if(contract=="random" && Simulator.RandomBool()) value^=1;
                        chip.OutputPins[0].State=value;
                        calls.Add((tick,chip.ID,x,count,value));
                        if(fail) throw new ApplicationException("extension fault");
                    }
                    var effects=LogicEffects.State|LogicEffects.Time|LogicEffects.OutputEffect|LogicEffects.ExternalInput;
                    if(contract=="delay") effects|=LogicEffects.Delay;
                    if(contract=="random") effects|=LogicEffects.Random;
                    lib.RegisterLogic(fn.ChipType,contract=="unknown" ? new LogicExtension(Invoke,"opaque") :
                        new LogicExtension(Invoke,contract,new LogicContract(contract=="invalid"?2UL:1UL,1,
                            effects,LogicZPolicy.Consume,1,contract=="delay"?7:0)));
                    var expected=new List<(long tick,int id,uint input,uint state,uint output)>();
                    var hashes=new ulong[12];
                    SimChip last=null;
                    foreach(string path in new[]{"reference","events","scalar","auto"})
                    for(int opening=0;opening<2;opening++)
                    {
                        Simulator.Reset(145);
                        Simulator.Model=model;
                        Simulator.DenseReference=path=="reference";
                        Simulator.Burst=path=="auto";
                        EventPlan.MixedEnabled=path is "scalar" or "auto";
                        var root=Simulator.BuildSimChip(desc,lib);
                        var first=root.GetSubChipFromID(8001);
                        Check(first.InternalState[0]==1 && first.InternalState[1]==0 &&
                            (last==null || last.InternalState!=first.InternalState && last.InputPins[0]!=first.InputPins[0]),
                            "extension reopen shared mutable data");
                        last=first;
                        calls.Clear();
                        fail=false;
                        for(int window=0;window<hashes.Length;window++)
                        {
                            external=(uint)(window/2&1);
                            if(window==5 && EventPlan.RecoverSnapshotBatches && contract=="observed" && model==PropagationModel.Snapshot && path!="reference")
                            {
                                Simulator.AddPin(root,9201,false,1);
                                Simulator.RemovePin(root,9201);
                                Simulator.ApplyModifications();
                            }
                            root.InputPins[0].State=(uint)(window/4&1);
                            int left=23;
                            while(left>0)
                            {
                                if(path is "reference" or "events" || Simulator.simulationFrame==0 || left==1)
                                {
                                    Simulator.RunSimulationStep(root,null,audio);
                                    left--;
                                }
                                else left-=Simulator.RunBatch(root,null,audio,left);
                            }
                            Simulator.RestoreViews();
                            Check(calls.Count==2*23*(window+1),"lost mandatory invocation");
                            ulong hash=Digest(root,Simulator.Pcg);
                            if(path=="reference" && opening==0) hashes[window]=hash;
                            else Check(hashes[window]==hash,$"extension state {model} {contract} {path} {window}");
                        }
                        if(path=="reference" && opening==0) expected.AddRange(calls);
                        else Check(calls.SequenceEqual(expected),$"extension order {model} {contract} {path}");
                        int batches=Simulator.Plan?.Mixed?.Calls??0;
                        Check((batches>0)==(contract=="observed" && EventPlan.MixedEnabled),"extension dispatch");
                        fail=true;
                        int before=calls.Count;
                        try
                        {
                            if(batches>0) Simulator.RunBatch(root,null,audio,7);
                            else Simulator.RunSimulationStep(root,null,audio);
                            Check(false,"extension exception swallowed");
                        }
                        catch(ApplicationException e) when(e.Message=="extension fault") {}
                        long failedTick=Simulator.simulationFrame;
                        int blocked=0;
                        for(int retry=0;retry<2;retry++)
                        {
                            try
                            {
                                if(retry==0) Simulator.RunSimulationStep(root,null,audio);
                                else Simulator.RunBatch(root,null,audio,3);
                            }
                            catch(InvalidOperationException e) when(e.Message.Contains("failed logic callback")) { blocked++; }
                        }
                        Check(blocked==2 && calls.Count==before+1 && Simulator.simulationFrame==failedTick,
                            "extension effect repeated after fault");
                        log.WriteLine($"{model},{contract},{path},{opening},{failedTick-1},{before},{batches},{hashes.Last():x16},{calls.Count-before},{blocked}");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=savedModel;
                Simulator.DenseReference=dense;
                Simulator.Burst=burst;
                EventPlan.MixedEnabled=mixed;
            }
        }

        static void VerifyGraph145()
        {
            using var log=new StreamWriter(folder+"/graph145.csv"){AutoFlush=true};
            log.WriteLine("vertices,trial,visited,changed,private_rows,private_labels,edit_us,allocated_bytes");
            foreach(int n in new[]{64,4096,65536})
            {
                var edges=Enumerable.Range(0,n).Select(_=>new List<int>()).ToArray();
                for(int i=0;i+1<n;i+=2) edges[i].Add(i+1);
                var image=new EditableGraph.Image(edges,Enumerable.Range(0,n).ToArray(),n);
                for(int trial=0;trial<35;trial++)
                {
                    var graph=new EditableGraph(image);
                    long bytes=GC.GetAllocatedBytesForCurrentThread();
                    long start=Stopwatch.GetTimestamp();
                    graph.Edit(1,0,true);
                    double us=(Stopwatch.GetTimestamp()-start)*1e6/Stopwatch.Frequency;
                    bytes=AllocatedSince(bytes);
                    Check(graph.Count==n-1 && graph.Changed==2 && graph.PrivateRows==2 &&
                        graph.PrivateLabels==1 && graph.Visited==4,"graph copied unrelated rows");
                    log.WriteLine($"{n},{trial},{graph.Visited},{graph.Changed},{graph.PrivateRows},{graph.PrivateLabels},{us:F3},{bytes}");
                    graph.Edit(1,0,true);
                    graph.Edit(1,0,false);
                    Check(graph.Count==n-1,"duplicate edge lost");
                    graph.Edit(1,0,false);
                    graph.Edit(0,1,false);
                    Check(graph.Count==n && graph.RemoveVertex(1) && graph.AddVertex()==1,"slot reuse");
                    graph.Edit(1,0,true);
                    Check(graph.Count==n && !graph.RemoveVertex(0),"old slot edges revived");
                    int extra=graph.AddVertex();
                    graph.Edit(0,extra,true);
                    graph.Edit(extra,1,true);
                    Check(graph.Count==n-1,"new vertex missed SCC");
                    graph.Edit(extra,1,false);
                    graph.Edit(0,extra,false);
                    Check(graph.RemoveVertex(extra) && graph.Count==n,"new vertex removal");
                    Check(edges[0].Count==1 && edges[1].Count==0 && image.Component[0]==0 &&
                        image.Component[1]==1,"mutated shared image");
                }
            }
            // Compare partitions independently of the chosen representative.
            const int size=29;
            var random=new Random(7145);
            var expected=Enumerable.Range(0,size).Select(i=>new List<int>{(i/3)*3}).ToArray();
            for(int i=0;i<size-1;i+=3) expected[i].Add(i+1);
            var initial=expected.Select(row=>new List<int>(row)).ToArray();
            var labels=DefinitionCompiler.Components(initial);
            var live=new EditableGraph(new EditableGraph.Image(initial,labels,labels.Distinct().Count()));
            for(int t=0;t<2048;t++)
            {
                int from=random.Next(size);
                var row=expected[from];
                bool add=row.Count==0 || (row.Count<5 && random.Next(3)==0);
                int to=add ? random.Next(size) : row[random.Next(row.Count)];
                if(add) row.Add(to); else row.Remove(to);
                live.Edit(from,to,add);
                var full=DefinitionCompiler.Components(expected);
                Check(live.Count==full.Distinct().Count(),"wrong SCC count at "+t);
                for(int i=0;i<size;i++)
                for(int j=0;j<i;j++)
                    Check((live.ComponentOf(i)==live.ComponentOf(j))==(full[i]==full[j]),"wrong SCC partition");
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
                VerifyActive145();
                VerifyLayout145();
                VerifyImages145();
                VerifyMixedImages145();
                VerifySlotImages145();
                VerifyGraph145();
                VerifyExtensions145();
                VerifyRegionJournal145();
                VerifyOrderedWires145();
                VerifySections145(false);
                VerifySections145(true);
                VerifyOrderedStorage145();
                VerifyLocalDrivers145();
                VerifyShared145();
                VerifyPorts145();
                VerifyOrderedTimers145();
                VerifyEditGroups145();
                VerifySnapshotPages145();
                VerifySectionConflicts145();
                VerifyRouteOrder145();
                VerifyRouteConflict145();
                VerifyDriverEdits145();
                VerifyResolverSlots145();
                VerifySparse145();
                VerifyLeaves145();
                VerifyQueue145();
                VerifyTransfers145();
                VerifyRoutes145();
                VerifyBusEdit145();
                VerifyHeld145();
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
