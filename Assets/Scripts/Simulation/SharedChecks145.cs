#if SIM_TEST || UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DLS.Description;
using DLS.Game;
using DLS.SaveSystem;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        sealed class SharedBoard
        {
            internal readonly ChipDescription[] versions;
            internal readonly ChipDescription host;
            internal readonly ChipLibrary lib;
            internal readonly int ram,clock,pulse;
            internal const int Left=5001,Right=5002,Observer=5003,First=10;
            internal SharedBoard(int padding,int size,bool ports,bool pure)
            {
                ChipDescription Leaf(bool changed)
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var b=c.Input();
                    c.Output(c.Gate("NAND",a,changed && !ports ? b : a));
                    if(changed && ports) c.Input();
                    if(!pure) c.Gate("CLOCK");
                    return c.Description("shared leaf");
                }
                versions=new[]{Leaf(false),Leaf(true)};
                ChipDescription Parent(string name)
                {
                    var c=new Circuit();
                    var a=c.Input();
                    var b=c.Input();
                    var leaf=versions[0];
                    c.Output(new PinAddress(First,leaf.OutputPins[0].ID));
                    for(int i=0;i<size;i++)
                    {
                        c.Wire(a,new PinAddress(First+i,leaf.InputPins[0].ID));
                        c.Wire(b,new PinAddress(First+i,leaf.InputPins[1].ID));
                    }
                    var d=c.Description(name);
                    d.SubChips=Enumerable.Range(First,size).Select(id=>new SubChipDescription{ID=id,Name=leaf.Name}).ToArray();
                    return d;
                }
                var left=Parent("left parent");
                var right=Parent("right parent");
                var sub=new Circuit();
                sub.Output(sub.Gate("NAND",sub.Input()));
                if(!pure) sub.Gate("CLOCK");
                var watch=sub.Description("unrelated");
                var board=new Circuit();
                var x=board.Input();
                var y=board.Input();
                ram=board.Gate("dev.RAM-8").PinOwnerID;
                var clk=board.Gate("CLOCK");
                clock=clk.PinOwnerID;
                var edge=board.Gate("PULSE",x);
                pulse=edge.PinOwnerID;
                foreach(int id in new[]{Left,Right})
                {
                    board.Wire(x,new PinAddress(id,left.InputPins[0].ID));
                    board.Wire(y,new PinAddress(id,left.InputPins[1].ID));
                    board.Output(new PinAddress(id,left.OutputPins[0].ID));
                }
                board.Wire(x,new PinAddress(Observer,watch.InputPins[0].ID));
                board.Output(new PinAddress(Observer,watch.OutputPins[0].ID));
                board.Output(clk);
                board.Output(edge);
                for(int i=0;i<padding;i++) board.Gate("NAND");
                host=board.Description("shared host");
                host.SubChips[2].InternalData=new uint[]{13,0,0};
                host.SubChips=host.SubChips.Concat(new[]{
                    new SubChipDescription{ID=Left,Name=left.Name},new SubChipDescription{ID=Right,Name=right.Name},
                    new SubChipDescription{ID=Observer,Name=watch.Name}}).ToArray();
                var chips=new[]{host,left,right,watch,versions[0]};
                foreach(var d in chips.Append(versions[1]))
                    for(int i=0;i<d.Wires.Length;i++) d.Wires[i].Points=new UnityEngine.Vector2[2];
                lib=new ChipLibrary(chips,new[]{"CLOCK","dev.RAM-8","NAND","PULSE"}.Select(library.GetChipDescription).ToArray());
            }
        }

        // A command names a complete, valid definition. Undo/redo must match
        // the journal cursor even when replaying a shortened failing prefix.
        static bool SharedJournal(int[] commands)
        {
            int cursor=0,limit=0;
            foreach(int cmd in commands)
                if(cmd==-1) { if(cursor==0) return false; cursor--; }
                else if(cmd==-2) { if(cursor==limit) return false; cursor++; }
                else if(cmd>=0) limit=++cursor;
            return true;
        }

        static ChipDescription SharedVersion(int version)
        {
            var c=new Circuit();
            var a=c.Input();
            var b=c.Input();
            var gate=c.Gate("NAND",a,version==1 ? b : a);
            c.Output(gate);
            c.Gate(version==2 ? "NAND" : "CLOCK");
            if(version==3 || version==4)
            {
                c.Input(version==3 ? PinBitCount.Bit4 : PinBitCount.Bit8);
            }
            if(version==5 || version==6)
            {
                var x=c.Gate("NAND",a);
                var y=c.Gate("NAND",x);
                if(version==6) c.Wire(y,new PinAddress(x.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID));
            }
            if(version==7) c.Wire(b,new PinAddress(gate.PinOwnerID,library.GetChipDescription("NAND").InputPins[1].ID));
            if(version==8) { c.Gate("CLOCK"); c.Gate("CLOCK"); }
            if(version==9) c.Output(b);
            var d=c.Description("shared leaf");
            if(version==3 || version==4) Array.Reverse(d.InputPins);
            foreach(int i in Enumerable.Range(0,d.Wires.Length)) d.Wires[i].Points=new UnityEngine.Vector2[2];
            return d;
        }

        // Exercise the editor's real undo stack and the on-disk save path.
        // Use a private absolute project path, never the player's projects.
        static void VerifySharedSave()
        {
            var previous=Project.ActiveProject;
            try
            {
                Simulator.Reset(1457);
                var board=new SharedBoard(0,1,false,false);
                var lib=board.lib;
                var leaf=board.versions[0];
                string dir=Path.GetFullPath(Path.Combine(folder,"shared-undo"));
                var project=new Project(new ProjectDescription{ProjectName=dir,DeterministicSeed=1457},lib);
                lib.CacheDirectory=null;
                lib.InvalidatePlans();
                project.controller=new ChipInteractionController(project);
                var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(leaf,lib);
                Check(!failed,"leaf load");
                dev.SetSimChip(Simulator.BuildSimChip(leaf,lib));
                project.SetNewActiveDevChip(dev);
                var extra=new SubChipInstance(library.GetChipDescription("NAND"),
                    new SubChipDescription{ID=8001,Name="NAND"});
                dev.AddNewSubChip(extra,false);
                dev.UndoController.RecordAddElements(new System.Collections.Generic.List<IMoveable>{extra},false);
                Simulator.ApplyModifications();
                Check(dev.SimChip.TryGetSubChipFromID(8001).success,"missing added gate");
                dev.UndoController.TryUndo();
                Simulator.ApplyModifications();
                Check(!dev.SimChip.TryGetSubChipFromID(8001).success,"undo gate");
                var saved=DescriptionCreator.CreateChipDescription(dev);
                project.SaveLibraryChip(saved,false);
                string path=Path.Combine(dir,"Chips",leaf.Name+".json");
                string before=File.ReadAllText(path);
                bool locked=false;
                using(File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None))
                {
                    try { project.SaveLibraryChip(board.versions[1],true); }
                    catch(IOException) { locked=true; }
                }
                Check(locked && File.ReadAllText(path)==before && lib.GetChipDescription(leaf.Name)==saved &&
                    Simulator.PendingEditCount==0,"failed save published");
                var restored=Serializer.DeserializeChipDescription(File.ReadAllText(path));
                var (copy,error)=DevChipInstance.LoadFromDescriptionTest(restored,lib);
                Check(!error && copy.GetSubchips().Count()==leaf.SubChips.Length &&
                    copy.GetSubchips().All(c=>c.ID!=8001) && copy.Wires.Count==leaf.Wires.Length,"undo reload");
                lib.NotifyChipSaved(restored);
                var root=Simulator.BuildSimChip(board.host,lib);
                root.InputPins[0].State=1;
                var audio=new SimAudio();
                for(int i=0;i<32;i++) Simulator.RunSimulationStep(root,null,audio);
                Check(root.OutputPins[0].State==0 && root.OutputPins[1].State==0,"undo parent outputs");
            }
            finally
            {
                Simulator.Reset();
                Project.ActiveProject=previous;
            }
        }

        static void SharedOpening()
        {
            var prior=Simulator.Model;
            bool enabled=EventPlan.SharedOrder;
            using var log=new StreamWriter(folder+"/shared-open.csv"){AutoFlush=true};
            log.WriteLine("model,trial,fast,compile,prepare,step,total,heap,hash");
            double us=1e6/Stopwatch.Frequency;
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                for(int trial=-2;trial<11;trial++)
                for(int side=0;side<2;side++)
                {
                    EventPlan.SharedOrder=(trial&1)==side;
                    ArtifactCache.MeasureLegacyGraph=!EventPlan.SharedOrder;
                    Simulator.Reset(1457);
                    Simulator.Model=model;
                    var board=new SharedBoard(4096,1,false,false);
                    board.lib.CacheDirectory=null;
                    board.lib.InvalidatePlans();
                    var audio=new SimAudio();
                    long heap=GC.GetTotalMemory(true);
                    long start=Stopwatch.GetTimestamp();
                    var def=board.lib.Compiler.Compile(board.host);
                    long compiled=Stopwatch.GetTimestamp();
                    var root=DefinitionCompiler.Instantiate(def,-1,null);
                    Simulator.Prepare(root);
                    long prepared=Stopwatch.GetTimestamp();
                    Simulator.RunSimulationStep(root,null,audio);
                    long end=Stopwatch.GetTimestamp();
                    long retained=GC.GetTotalMemory(true)-heap;
                    if(trial>=0)
                        log.WriteLine($"{model},{trial},{EventPlan.SharedOrder},{(compiled-start)*us:F1},{(prepared-compiled)*us:F1},{(end-prepared)*us:F1},{(end-start)*us:F1},{retained},{Digest(root,1):x16}");
                }
            }
            finally
            {
                Simulator.Reset();
                EventPlan.SharedOrder=enabled;
                ArtifactCache.MeasureLegacyGraph=false;
                Simulator.Model=prior;
            }
        }

        static void VerifyShared145()
        {
            bool enabled=EventPlan.SharedOrder,native=Simulator.Native,tables=Simulator.UseTables;
            var prior=Simulator.Model;
            int period=Simulator.stepsPerClockTransition;
            const int seed=1457;
            using var log=new StreamWriter(folder+"/journal145.csv"){AutoFlush=true};
            log.WriteLine("seed,initial,mode,command,version,phase,tick,hash,metadata,pcg,draws,local");
            try
            {
                Simulator.Native=Simulator.UseTables=false;
                Simulator.stepsPerClockTransition=7;
                VerifySharedSave();
                var keys=new SharedBoard(64,2,false,false);
                foreach(var chip in keys.lib.allChips)
                    Check(ArtifactCache.SameGraphKey(keys.lib.Compiler.Compile(chip,false)), "graph key "+chip.Name);
                var random=new Random(seed);
                // -3 switch, -4 abort at the publication boundary, -5 step.
                int[] commands=new[]{1,0,-1,-2,-4,1,0,2,0,3,4,9,0,8,-1,-2,0,5,6,5,0,7,1,-3,0,1,0}
                    .Concat(Enumerable.Range(0,24).Select(_=>random.Next(10))).Concat(new[]{0,1,0}).ToArray();
                Check(SharedJournal(commands) && !SharedJournal(new[]{-1}),"invalid shared journal");
                foreach(var initial in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                {
                    var expected=new System.Collections.Generic.List<string>();
                    foreach(bool fast in new[]{false,true})
                    {
                        EventPlan.SharedOrder=enabled && fast;
                        Simulator.Model=initial;
                        Simulator.Reset(seed);
                        var board=new SharedBoard(64,1,false,false);
                        var lib=board.lib;
                        var root=Simulator.BuildSimChip(board.host,lib);
                        var affected=board.host.SubChips.Where(s=>s.ID==SharedBoard.Left || s.ID==SharedBoard.Right).ToArray();
                        var audio=new SimAudio();
                        var history=new System.Collections.Generic.List<int>{0};
                        int version=0,cursor=0,point=0,index=0;
                        long hits=0;
                        var memory=root.GetSubChipFromID(board.ram).InternalState;
                        SimChip Leaf(int id)=>root.GetSubChipFromID(id).GetSubChipFromID(SharedBoard.First);
                        var left=Leaf(SharedBoard.Left);
                        var right=Leaf(SharedBoard.Right);
                        void Match(int cmd,string phase)
                        {
                            Simulator.RestoreViews();
                            var rng=Simulator.rng;
                            string row=$"{seed},{initial},{Simulator.Model},{cmd},{version},{phase},{Simulator.simulationFrame},{Digest(root,1):x16},{OrderMetadata(root,1):x16},{Simulator.Pcg},{rng.draws}";
                            string state=$"{row},{rng.i},{rng.j}";
                            if(!fast) expected.Add(state);
                            else if(state!=expected[point])
                            {
                                var prefix=commands.Take(index+1).ToArray();
                                Check(SharedJournal(prefix),"illegal replay");
                                File.WriteAllText(folder+"/shared-prefix.txt",$"seed={seed} initial={initial} point={point} phase={phase}\n{string.Join(",",prefix)}\n{expected[point]}\n{state}");
                                Check(false,"shared mismatch "+point+" "+state);
                            }
                            else log.WriteLine(row+","+Simulator.Plan.SharedTicks);
                            point++;
                        }
                        void Step(int cmd,string phase)
                        {
                            root.InputPins[0].State=(uint)(Simulator.simulationFrame%2);
                            root.InputPins[1].State=1;
                            long count=Simulator.Plan?.SharedTicks??0;
                            var plan=Simulator.Plan;
                            Simulator.RunSimulationStep(root,null,audio);
                            if(plan==Simulator.Plan) hits+=plan.SharedTicks-count;
                            Match(cmd,phase);
                        }
                        Step(-5,"prepare");
                        Step(-5,"warm");
                        for(;index<commands.Length;index++)
                        {
                            int cmd=commands[index];
                            if(cmd==-3)
                            {
                                Simulator.Model=Simulator.Model==PropagationModel.SimpleDLS ? PropagationModel.Snapshot : PropagationModel.SimpleDLS;
                                Step(cmd,"switch");
                                continue;
                            }
                            bool abort=cmd==-4;
                            if(cmd>=0)
                            {
                                history.RemoveRange(cursor+1,history.Count-cursor-1);
                                history.Add(cmd);
                                cursor++;
                            }
                            else if(!abort) cursor+=cmd==-1 ? -1 : 1;
                            int next=abort ? 1 : history[cursor];
                            long frame=Simulator.simulationFrame,revision=Simulator.Revision;
                            var old=left.GetSubChipFromID(5);
                            var oldPort=left.IndexedPort(6);
                            var checkpoint=abort ? Simulator.Plan.CheckpointWork() : null;
                            lib.NotifyChipSaved(SharedVersion(next));
                            Simulator.RefreshDependencies(root,lib,affected);
                            if(abort) Simulator.EditFault=()=>
                            {
                                Simulator.AddSubChip(root,library.GetChipDescription("CLOCK"),lib,8010,null);
                                throw new ApplicationException("shared abort");
                            };
                            bool caught=false;
                            try { Simulator.ApplyModifications(); }
                            catch(ApplicationException e) when(e.Message=="shared abort") { caught=true; }
                            finally { Simulator.EditFault=null; }
                            Check(caught==abort && Simulator.simulationFrame==frame,"shared paused transaction");
                            if(abort)
                            {
                                Check(checkpoint() && Simulator.Revision==revision && Simulator.PendingEditCount==1,
                                    "shared rollback");
                                lib.NotifyChipSaved(SharedVersion(version));
                                Match(cmd,"rollback");
                                Simulator.ApplyModifications();
                                Check(root.TryGetSubChipFromID(8010).success,"lost next frame");
                                for(int t=0;t<32;t++) Step(cmd,"resume");
                                continue;
                            }
                            Check(Leaf(SharedBoard.Left)==left && Leaf(SharedBoard.Right)==right &&
                                memory==root.GetSubChipFromID(board.ram).InternalState,"shared identity");
                            if((version==2)!=(next==2)) Check(old.Generation!=left.GetSubChipFromID(5).Generation,
                                "reused clock generation");
                            if(oldPort!=null && (next is 3 or 4 or 9) && version!=next)
                                Check(oldPort!=left.IndexedPort(6),"shared port width or direction reused");
                            version=next;
                            Simulator.Plan.RestoreVisible(left);
                            Match(cmd,"paused");
                            var mixed=Simulator.Plan.Mixed;
                            Step(cmd,"step");
                            if(index==0)
                            {
                                int remaining=128;
                                while(remaining>0) remaining-=Simulator.RunBatch(root,null,audio,remaining);
                                if(fast && enabled && initial==PropagationModel.SimpleDLS && EventPlan.MixedEnabled)
                                    Check(mixed!=null && mixed==Simulator.Plan.Mixed && mixed.EditedWires==4,
                                        "shared batch rebound");
                                Match(cmd,"batch");
                            }
                        }
                        for(int t=0;t<32;t++) Step(-5,"tail");
                        if(fast && enabled && initial==PropagationModel.SimpleDLS)
                            Check(hits>0,"shared local schedule never used");
                    }
                }
            }
            finally
            {
                Simulator.Reset();
                Simulator.Model=prior;
                Simulator.stepsPerClockTransition=period;
                EventPlan.SharedOrder=enabled;
                Simulator.Native=native;
                Simulator.UseTables=tables;
            }
        }

        static void SharedBench145(string[] args)
        {
            int at=Array.IndexOf(args,"-sharedSamples");
            int samples=at<0 ? 127 : int.Parse(args[at+1]);
            bool large=args.Contains("-sharedLarge");
            bool pure=args.Contains("-pureShared");
            bool sync=args.Contains("-syncEdits");
            Simulator.ProfileShared=args.Contains("-profileShared");
            using var log=new StreamWriter(folder+"/shared145.csv"){AutoFlush=true};
            log.WriteLine("model,size,padding,toggle,ports,trial,edit,save,index,submit,worker,commit,order,bind,step,view,total,ordered,executed,instances,wires,bytes,hash,metadata,pcg,draws,revision,local,checks,copies,stamps,refusal");
            var previous=Project.ActiveProject;
            bool native=Simulator.Native,lut=Simulator.UseTables,pack=Simulator.Pack;
            if(pure) Simulator.Native=Simulator.UseTables=false;
            try
            {
                foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
                foreach(int padding in large ? new[]{0} : new[]{4096,0,64})
                foreach(bool toggle in large ? new[]{false} : new[]{false,true})
                foreach(bool ports in large ? new[]{false,true} : new[]{false})
                {
                    int size=large ? 1024 : 1;
                    var board=new SharedBoard(padding,size,ports,pure);
                    var lib=board.lib;
                    string path=Path.GetFullPath(Path.Combine(folder,"save-"+model+"-"+padding+"-"+toggle+"-"+ports));
                    var settings=new ProjectDescription{ProjectName=path,Propagation=model,Prefs_SimPaused=true,
                        Prefs_SimStepsPerClockTick=7,DeterministicSeed=1457,StarredList=new(),ChipCollections=new()};
                    var project=new Project(settings,lib){audioState=new AudioState()};
                    lib.CacheDirectory=null;
                    lib.InvalidatePlans();
                    Simulator.Model=model;
                    var (dev,failed)=DevChipInstance.LoadFromDescriptionTest(board.host,lib);
                    Check(!failed,"shared host load");
                    var root=Simulator.BuildSimChip(board.host,lib);
                    dev.SetSimChip(root);
                    project.SetNewActiveDevChip(dev);
                    Simulator.Prepare(root);
                    var plan=Simulator.Plan;
                    var data=root.GetSubChipFromID(board.ram).InternalState;
                    var timer=root.GetSubChipFromID(board.clock);
                    var observer=root.GetSubChipFromID(SharedBoard.Observer);
                    var pins=dev.GetInputPins();
                    using var published=new AutoResetEvent(false);
                    long end=0;
                    project.SharedPublished=time=>{ end=time; published.Set(); };
                    int version=0;
                    double us=1e6/Stopwatch.Frequency;
                    try
                    {
                        project.StartSimulation();
                        for(int trial=-8;trial<samples;trial++)
                        foreach(bool edit in new[]{false,true})
                        {
                            long start,save,index,submit;
                            long local=plan.SharedTicks,checks=plan.SharedChecks,copies=plan.SharedCopies,stamps=plan.SharedStamps;
                            long ordered=Simulator.OrderedChildren,executed=plan.Executed,revision=Simulator.Revision;
                            using(project.EnterFrame())
                            {
                                Simulator.SharedBindTicks=Simulator.SharedOrderTicks=0;
                                pins[0].Pin.PlayerInputState=toggle ? (uint)(edit ? 1 : 0) : 1u;
                                pins[1].Pin.PlayerInputState=0;
                                start=save=index=Stopwatch.GetTimestamp();
                                if(edit)
                                {
                                    var leaf=board.versions[version^=1];
                                    project.SaveLibraryChip(leaf,true);
                                    save=project.SharedSaved;
                                    index=project.SharedIndexed;
                                }
                                project.RequestSharedStep();
                                submit=Stopwatch.GetTimestamp();
                            }
                            Check(published.WaitOne(15000),"shared worker "+project.Diagnostic);
                            using(project.EnterFrame())
                            {
                                Check(project.Diagnostic==null && dev.PublishedRevision==revision+(edit?1:0) &&
                                    Simulator.Plan==plan && dev.SimChip==root,"shared publication "+project.Diagnostic);
                                Check(root.GetSubChipFromID(board.ram).InternalState==data && root.GetSubChipFromID(board.clock)==timer &&
                                    root.GetSubChipFromID(SharedBoard.Observer)==observer,"unrelated state");
                                if(Simulator.ProfileShared) foreach(var element in dev.Elements)
                                {
                                    if(element is DevPinInstance port && !port.IsInputPin)
                                        Check(port.Pin.State==root.GetSimPinFromAddress(port.Pin.Address).State,"published port");
                                    if(element is SubChipInstance sub)
                                        foreach(var pin in sub.OutputPins)
                                            Check(pin.State==root.GetSimPinFromAddress(pin.Address).State,"published output");
                                }
                                if(model==PropagationModel.SimpleDLS)
                                {
                                    uint expected=(!edit && toggle || version==1 && !ports) ? 1u : 0u;
                                    Check(root.OutputPins[0].State==expected && root.OutputPins[1].State==expected,
                                        $"shared value {trial} edit={edit} expected={expected} got={root.OutputPins[0].State}");
                                }
                                if(edit) Check(plan.RelinkedInstances==3+2*size && plan.RelinkedWires>=2*size,"missing relink");
                                Simulator.RestoreViews();
                                if(trial<0) continue;
                                long worker=edit && !sync ? project.EditPreparationTicks : 0;
                                long commit=edit && !sync ? project.EditCommitTicks : 0;
                                long bytes=allocationCounter && edit && !sync ? project.EditWorkerBytes : -1;
                                log.WriteLine($"{model},{size},{padding},{toggle},{ports},{trial},{edit},{(save-start)*us:F1},{(index-save)*us:F1},{(submit-index)*us:F1},{worker*us:F1},{commit*us:F1},{Simulator.SharedOrderTicks*us:F1},{Simulator.SharedBindTicks*us:F1},{project.SharedStepTicks*us:F1},{project.EditViewTicks*us:F1},{(end-start)*us:F1},{Simulator.OrderedChildren-ordered},{plan.Executed-executed},{(edit?plan.RelinkedInstances:0)},{(edit?plan.RelinkedWires:0)},{bytes},{Digest(root,1):x16},{OrderMetadata(root,1):x16},{Simulator.Pcg},{Simulator.rng.draws},{Simulator.Revision-revision},{plan.SharedTicks-local},{plan.SharedChecks-checks},{plan.SharedCopies-copies},{plan.SharedStamps-stamps},{(edit?plan.SharedFallback:null)}");
                            }
                        }
                    }
                    finally { project.NotifyExit(); }
                }
            }
            finally
            {
                Simulator.ProfileShared=false;
                Simulator.Native=native;
                Simulator.UseTables=lut;
                Simulator.Pack=pack;
                Project.ActiveProject=previous;
            }
        }
    }
}
#endif
